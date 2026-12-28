using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering.Universal;

/// <summary>
/// Temp/ClaudeShot.request: plays (if not playing), waits ("wait N" s, default 6) and saves the Game view to
/// Temp/ClaudeShot.png (Claude reads the image), then leaves play mode if it entered it. Content "name X" saves
/// Temp/ClaudeShot_X.png instead (before / after pairs). Content "cells" also renders the red cell nearest the player
/// from a fixed spot with a temporary camera (the main one's settings): close (_cellNear) and 80 m off (_cellFar), so
/// a surface look can be compared across runs whatever the random world put in the main view. Content "grab": the
/// nearest white cell is put beside the player (to the camera's right) and grabs it, and the view is saved at
/// GrabTimes after (_g0.._g4): the slime wrap (SlimeWrap) as it happens. Kept apart from EditorRequests so editing one doesn't touch the
/// other mid-run. Content "swarm N": N swarm agents spawned round the player as play starts. "school Kind N": a school of
/// N agents of that swarm kind (Antibody, Exosome) put 14 m in front of the camera 2.5 s before the shot. "colours": + the menu's swatches open and the virus hovered. "menu": the
/// menu scene (GameScene.ToMenu, as the pause menu's MAIN MENU) then the shot.
/// </summary>
[InitializeOnLoad]
static class ShotRequest
{
    const string Request = "Temp/ClaudeShot.request", Key = "ShotRequest.phase";
    static double s_at;    // static-ok: editor request timing, cleared when the request ends
    static bool s_taken;   // static-ok: as above
    static int s_grabShot = -1; // static-ok: as above
    static double s_grabAt;     // static-ok: as above
    static readonly float[] GrabTimes = { 0.25f, 0.7f, 1.3f, 2.1f, 3.2f };
    static readonly float[] DashTimes = { 0.05f, 0.12f, 0.22f, 0.4f, 0.75f }; // "dash": shots after the press
    static int s_dashShot = -1; // static-ok: editor test sequencing
    static double s_dashAt;     // static-ok: as above
    static bool s_dashing;      // static-ok: as above
    static WhiteBloodCell s_grabber; // static-ok: the cell made to grab, for the framing camera
    static int s_verifyStep = -1;    // static-ok: editor verify shot sequence
    static double s_verifyAt;        // static-ok: as above
    static bool s_verifyShotTaken;   // static-ok: as above
    static GameObject s_verifyObj;   // static-ok: temporary AutoVirus instance for agents shot
    static Surface s_verifySurface;  // static-ok: target cell for ping shot
    static bool s_stayArmed;         // static-ok: true only in the domain where a mid-play request was read
    static bool s_camTaken;          // static-ok: true while ShotRequest overrides Camera.main
    static Vector3 s_camLocalPos;    // static-ok: saved Camera.main localPosition before override
    static Quaternion s_camLocalRot; // static-ok: saved Camera.main localRotation before override

    static ShotRequest()
    {
        if (!EditorApplication.isPlayingOrWillChangePlaymode) ClearState();
        EditorApplication.update += Update;
        EditorApplication.playModeStateChanged += state =>
        {
            if (state is PlayModeStateChange.ExitingPlayMode or PlayModeStateChange.EnteredEditMode) ClearState();
        };
    }

    internal static void ClearState()
    {
        SessionState.EraseString(Key);
        SessionState.EraseFloat(Key + ".wait");
        SessionState.EraseFloat(Key + ".breachR");
        SessionState.EraseString(Key + ".file");
        SessionState.EraseString(Key + ".school");
        SessionState.EraseInt(Key + ".swarm");
        SessionState.EraseBool(Key + ".cells");
        SessionState.EraseBool(Key + ".grab");
        SessionState.EraseBool(Key + ".head");
        SessionState.EraseBool(Key + ".dash");
        SessionState.EraseBool(Key + ".menu");
        SessionState.EraseBool(Key + ".colours");
        SessionState.EraseBool(Key + ".verify");
        SessionState.EraseBool(Key + ".currents");
        SessionState.EraseBool(Key + ".breach");
        SessionState.EraseBool(Key + ".wallwalk");
        s_at = 0;
        s_taken = false;
        s_stayArmed = false;
        s_grabShot = -1;
        s_grabAt = 0;
        s_grabber = null;
        s_dashShot = -1;
        s_dashAt = 0;
        s_dashing = false;
        s_verifyStep = -1;
        s_verifyAt = 0;
        s_verifyShotTaken = false;
        s_verifySurface = null;
        if (s_verifyObj) { Object.DestroyImmediate(s_verifyObj); s_verifyObj = null; }
        VirusMovement.DebugMove = Vector3.zero;
        MainMenu.ShotColours = false;
        RestoreCamera();
    }

    static void TakeOverCamera(Camera main)
    {
        if (!main) return;
        if (!s_camTaken)
        {
            s_camTaken = true;
            s_camLocalPos = main.transform.localPosition;
            s_camLocalRot = main.transform.localRotation;
        }
        UniversalCamera uc = main.GetComponentInParent<UniversalCamera>();
        if (uc) uc.enabled = false;
    }

    static void RestoreCamera()
    {
        if (!s_camTaken) return;
        s_camTaken = false;
        Camera main = Camera.main;
        if (!main) return;
        UniversalCamera uc = main.GetComponentInParent<UniversalCamera>();
        if (uc)
        {
            uc.enabled = true;
            if (main.transform != uc.transform)
            {
                main.transform.localPosition = s_camLocalPos;
                main.transform.localRotation = s_camLocalRot;
            }
        }
    }

    static void Update()
    {
        if (File.Exists(Request) && !EditorApplication.isCompiling)
        {
            string ask = File.ReadAllText(Request);
            File.Delete(Request);
            LegShot.ClearState();
            ClearState();
            Match wait = Regex.Match(ask, @"wait\s+([\d.]+)"), name = Regex.Match(ask, @"name\s+(\w+)");
            bool stay = EditorApplication.isPlaying;
            s_stayArmed = stay;
            SessionState.SetString(Key, stay ? "stay" : "exit");
            SessionState.SetFloat(Key + ".wait", wait.Success ? float.Parse(wait.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 6f);
            SessionState.SetString(Key + ".file", name.Success ? $"Temp/ClaudeShot_{name.Groups[1].Value}.png" : "Temp/ClaudeShot.png");
            SessionState.SetBool(Key + ".cells", ask.Contains("cells"));
            SessionState.SetBool(Key + ".grab", ask.Contains("grab"));
            SessionState.SetBool(Key + ".head", ask.Contains("head"));
            SessionState.SetBool(Key + ".dash", ask.Contains("dash"));
            SessionState.SetBool(Key + ".menu", ask.Contains("menu"));
            SessionState.SetBool(Key + ".colours", ask.Contains("colours"));
            SessionState.SetBool(Key + ".verify", ask.Contains("verify"));
            SessionState.SetBool(Key + ".currents", ask.Contains("currents"));
            SessionState.SetBool(Key + ".breach", ask.Contains("breach"));
            SessionState.SetBool(Key + ".wallwalk", ask.Contains("wallwalk"));
            Match breachR = Regex.Match(ask, @"breach\s+([\d.]+)");
            SessionState.SetFloat(Key + ".breachR", breachR.Success ? float.Parse(breachR.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 42f);
            Match swarm = Regex.Match(ask, @"swarm\s+(\d+)");
            SessionState.SetInt(Key + ".swarm", swarm.Success ? int.Parse(swarm.Groups[1].Value) : 0);
            Match school = Regex.Match(ask, @"school\s+(\w+)\s+(\d+)");
            SessionState.SetString(Key + ".school", school.Success ? school.Groups[1].Value + " " + school.Groups[2].Value : "");
            if (!stay) EditorRequests.Play();
            return;
        }
        string phase = SessionState.GetString(Key, "");
        if (phase == "" || !EditorApplication.isPlaying) return;
        if (phase == "stay" && !s_stayArmed) { ClearState(); return; }
        if (phase == "exit" && s_at == 0 && !SessionState.GetBool("Viral.Automated", false)) { ClearState(); return; }
        Application.runInBackground = true; // an unfocused editor runs no play-mode frames
        double now = EditorApplication.timeSinceStartup;
        if (s_at == 0)
        {
            s_at = now + SessionState.GetFloat(Key + ".wait", 6f);
            if (SessionState.GetBool(Key + ".menu", false)) // "menu": to the menu scene as a player gets there (not automated)
            {
                SessionState.SetBool(Key + ".menu", false);
                SessionState.SetBool("Viral.Automated", false);
                GameScene.ToMenu();
            }
            int swarm = SessionState.GetInt(Key + ".swarm", 0); // "swarm N": N agents round the player first
            if (swarm > 0) { Swarm.Spawn(swarm); SessionState.SetInt(Key + ".swarm", 0); }
        }
        if (SessionState.GetBool(Key + ".colours", false) && now >= s_at - 1.5 && MainMenu.IsOpen)
        {
            SessionState.SetBool(Key + ".colours", false);
            MainMenu.ShotColours = true; // "colours": the menu's swatches open, the virus as pointed at
        }
        string schoolAsk = SessionState.GetString(Key + ".school", "");
        if (schoolAsk != "" && now >= s_at - 2.5 && Camera.main)
        {
            SessionState.SetString(Key + ".school", "");
            string[] parts = schoolAsk.Split(' ');
            Transform cam = Camera.main.transform;
            Vector3 at = cam.position + cam.forward * 14f;
            Swarm.AddSchool(Swarm.KindOf(parts[0]), at, Vector3.zero, int.Parse(parts[1]), 12f, 7u); // velocity: relative to the blood
        }
        if (now < s_at) return;
        // "verify": 6 live main-camera shots checking agents, ping, stream outside/inside, and vortex outside/inside.
        if (SessionState.GetBool(Key + ".verify", false) && !s_taken)
        {
            if (!VerifyShots(now)) return;
            SessionState.SetBool(Key + ".verify", false);
            s_taken = true;
            s_at = now + 0.1;
            return;
        }
        // "currents": 4 live main-camera shots for stream outside/inside and vortex outside/inside.
        if (SessionState.GetBool(Key + ".currents", false) && !s_taken)
        {
            if (!CurrentsShots(now)) return;
            SessionState.SetBool(Key + ".currents", false);
            s_taken = true;
            s_at = now + 0.1;
            return;
        }
        if (SessionState.GetBool(Key + ".breach", false) && !s_taken)
        {
            if (!BreachShots(now)) return;
            SessionState.SetBool(Key + ".breach", false);
            s_taken = true;
            s_at = now + 0.1;
            return;
        }
        if (SessionState.GetBool(Key + ".wallwalk", false) && !s_taken)
        {
            if (!WallWalkShot(now)) return;
            SessionState.SetBool(Key + ".wallwalk", false);
            s_taken = true;
            s_at = now + 0.1;
            return;
        }
        // "head": open the head view with the synthesizer's menu out, give it 1.5 s to pop open, then the shot.
        if (SessionState.GetBool(Key + ".head", false) && !s_taken)
        {
            SessionState.SetBool(Key + ".head", false);
            Object.FindAnyObjectByType<VirusMovement>()?.DebugOpenHead();
            s_at = now + 1.5;
            return;
        }
        // "dash": the player dashes; shots through the release (the core's energy shattering).
        if (SessionState.GetBool(Key + ".dash", false) && !s_taken)
        {
            string stem = SessionState.GetString(Key + ".file", "Temp/ClaudeShot.png").Replace(".png", "");
            if (s_dashShot < 0)
            {
                Organism o = Object.FindAnyObjectByType<VirusMovement>()?.Organism;
                if (o) o.Press(Intent.Charge);
                s_dashAt = now; s_dashShot = 0; s_dashing = false;
                return;
            }
            if (s_dashShot == 0 && !s_dashing) // keep pressing until the dash has begun (a single press was sometimes lost)
            {
                Organism o = Object.FindAnyObjectByType<VirusMovement>()?.Organism;
                if (o && o.InState(o.flying.charging)) { s_dashing = true; s_dashAt = now; }
                else if (o && now - s_dashAt < 1.0) { o.Press(Intent.Charge); return; }
                else s_dashing = true; // gave up: shoot anyway
            }
            if (s_dashShot < DashTimes.Length)
            {
                if (now - s_dashAt < DashTimes[s_dashShot]) return;
                ScreenCapture.CaptureScreenshot(Path.GetFullPath($"{stem}_d{s_dashShot}.png"));
                s_dashShot++;
                return;
            }
            s_taken = true;
            s_at = now + 1.0;
            return;
        }
        if (SessionState.GetBool(Key + ".grab", false) && !s_taken)
        {
            string stem = SessionState.GetString(Key + ".file", "Temp/ClaudeShot.png").Replace(".png", "");
            if (s_grabShot < 0) { Grab(); s_grabAt = now; s_grabShot = 0; return; }
            if (s_grabShot < GrabTimes.Length)
            {
                if (now - s_grabAt < GrabTimes[s_grabShot]) return;
                ShootGrab($"{stem}_g{s_grabShot}.png");
                s_grabShot++;
                return;
            }
            s_taken = true;
            s_at = now + 1.0;
            return;
        }
        if (!s_taken)
        {
            string file = SessionState.GetString(Key + ".file", "Temp/ClaudeShot.png");
            ScreenCapture.CaptureScreenshot(Path.GetFullPath(file));
            if (SessionState.GetBool(Key + ".cells", false)) ShootCell(file.Replace(".png", ""));
            s_taken = true;
            s_at = now + 1.0; // written at the end of a frame
            return;
        }
        ClearState();
        if (phase == "exit") EditorApplication.isPlaying = false;
    }

    // The nearest white cell, put beside the player (camera's right, just clear of it) and made to grab it.
    static void Grab()
    {
        Camera main = Camera.main;
        VirusMovement player = Object.FindAnyObjectByType<VirusMovement>();
        if (!main || !player || !player.TryGetComponent(out Organism prey)) return;
        WhiteBloodCell best = null;
        float bestD = float.MaxValue;
        foreach (WhiteBloodCell c in Object.FindObjectsByType<WhiteBloodCell>(FindObjectsSortMode.None))
        {
            float d = (c.transform.position - player.transform.position).sqrMagnitude;
            if (d < bestD) { bestD = d; best = c; }
        }
        if (!best) { Debug.LogWarning("ShotRequest grab: no white cell"); return; }
        best.transform.position = player.transform.position + main.transform.right * (best.Radius + 1.6f);
        best.DebugGrab(prey);
        s_grabber = best;
    }

    // The grab from the side: both the cell and its catch in frame, looking across the arm.
    static void ShootGrab(string file)
    {
        VirusMovement player = Object.FindAnyObjectByType<VirusMovement>();
        if (!s_grabber || !player) { ScreenCapture.CaptureScreenshot(Path.GetFullPath(file)); return; }
        // Close on the catch (the wrap is the subject; wider views were blocked by passing cells), across the arm.
        Vector3 a = s_grabber.transform.position, b = player.transform.position;
        Vector3 across = Vector3.Cross(b - a, Vector3.up);
        if (across.sqrMagnitude < 1e-4f) across = Vector3.Cross(b - a, Vector3.right);
        Vector3 back = (a - b).normalized;
        Render(file, b + across.normalized * 4f + back * 1.2f + Vector3.up * 0.8f, b + back * 0.4f);
    }

    // A temporary copy of the main camera (its post-processing too) rendered from 'from' looking at 'at'.
    // FarField's stand-ins draw only into Camera.main: past WorldStreamer.RenderDistance things are missing here.
    static void Render(string file, Vector3 from, Vector3 at)
    {
        Camera main = Camera.main;
        if (!main) return;
        var go = new GameObject("Claude Shot Camera") { hideFlags = HideFlags.HideAndDontSave };
        var cam = go.AddComponent<Camera>();
        cam.CopyFrom(main);
        var data = go.AddComponent<UniversalAdditionalCameraData>();
        if (main.TryGetComponent(out UniversalAdditionalCameraData mainData)) data.renderPostProcessing = mainData.renderPostProcessing;
        var rt = new RenderTexture(1600, 900, 24, RenderTextureFormat.ARGB32);
        cam.targetTexture = rt;
        cam.aspect = 16f / 9f;
        go.transform.SetPositionAndRotation(from, Quaternion.LookRotation(at - from));
        cam.Render();
        RenderTexture.active = rt;
        var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
        tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
        RenderTexture.active = null;
        File.WriteAllBytes(Path.GetFullPath(file), tex.EncodeToPNG());
        Object.DestroyImmediate(tex);
        cam.targetTexture = null;
        Object.DestroyImmediate(go);
        rt.Release();
        Object.DestroyImmediate(rt);
    }

    // The red cell nearest the player, from a fixed angle: close (1.15 x its size) and far (80 m), rendered by a temporary
    // copy of the main camera into a texture.
    static void ShootCell(string stem)
    {
        Camera main = Camera.main;
        VirusMovement player = Object.FindAnyObjectByType<VirusMovement>();
        if (!main || !player) return;
        Surface best = null;
        float bestD = float.MaxValue;
        foreach (Surface s in Surface.All)
        {
            if (!s || !s.isCell || !s.Renderer) continue;
            float d = (s.Renderer.bounds.center - player.transform.position).sqrMagnitude;
            if (d < bestD) { bestD = d; best = s; }
        }
        if (!best) return;
        Bounds b = best.Renderer.bounds;
        Vector3 view = (main.transform.forward + Vector3.up * 0.35f).normalized; // a little from above, like the player
        var go = new GameObject("Claude Shot Camera") { hideFlags = HideFlags.HideAndDontSave };
        var cam = go.AddComponent<Camera>();
        cam.CopyFrom(main);
        var data = go.AddComponent<UniversalAdditionalCameraData>();
        if (main.TryGetComponent(out UniversalAdditionalCameraData mainData)) data.renderPostProcessing = mainData.renderPostProcessing;
        var rt = new RenderTexture(1600, 900, 24, RenderTextureFormat.ARGB32);
        cam.targetTexture = rt;
        cam.aspect = 16f / 9f;
        foreach (var (suffix, distance) in new[] { ("_cellNear", b.extents.magnitude * 1.15f), ("_cellFar", 80f) })
        {
            go.transform.position = b.center - view * distance;
            go.transform.rotation = Quaternion.LookRotation(view);
            cam.Render();
            RenderTexture.active = rt;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            RenderTexture.active = null;
            File.WriteAllBytes(Path.GetFullPath(stem + suffix + ".png"), tex.EncodeToPNG());
            Object.DestroyImmediate(tex);
        }
        cam.targetTexture = null;
        Object.DestroyImmediate(go);
        rt.Release();
        Object.DestroyImmediate(rt);
    }

    static bool VerifyShots(double now)
    {
        Camera main = Camera.main;
        VirusMovement player = Object.FindAnyObjectByType<VirusMovement>();
        Vessel vessel = Vessel.Active;
        if (!main || !player || !vessel) return false;
        TakeOverCamera(main);
        if (s_verifyStep < 0) { s_verifyStep = 0; s_verifyAt = 0; s_verifyShotTaken = false; }

        if (s_verifyStep == 0)
        {
            if (s_verifyAt == 0)
            {
                Vector3 p = player.transform.position;
                GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Viral/Prefabs/AutoVirus.prefab");
                if (prefab)
                {
                    s_verifyObj = Object.Instantiate(prefab, p + Vector3.right * 1.8f, Quaternion.identity);
                    if (s_verifyObj.TryGetComponent(out Rigidbody orb))
                        orb.linearVelocity = player.TryGetComponent(out Rigidbody prb) ? prb.linearVelocity : Vessel.FlowAt(p);
                }
                Swarm.Clear();
                int autoKind = Swarm.KindOf("AutoVirus");
                for (int i = 0; i < 10; i++)
                {
                    float a = i / 10f * Mathf.PI * 2f;
                    Vector3 scatter = new Vector3(Mathf.Cos(a) * 0.9f, Mathf.Sin(a) * 0.7f, (i % 3 - 1) * 0.6f);
                    Swarm.Add(autoKind, p - Vector3.right * 1.6f + scatter, Vector3.zero);
                }
                s_verifyAt = now + 0.75;
                s_verifyShotTaken = false;
            }
            if (!s_verifyShotTaken)
            {
                Vector3 mid = s_verifyObj ? (player.transform.position + s_verifyObj.transform.position) * 0.5f : player.transform.position;
                main.transform.position = mid - Vector3.forward * 5.2f + Vector3.up * 1.0f;
                main.transform.LookAt(mid);
                if (now >= s_verifyAt)
                {
                    ScreenCapture.CaptureScreenshot(Path.GetFullPath("Temp/ClaudeShot_agents.png"));
                    s_verifyShotTaken = true;
                    s_verifyAt = now + 0.35;
                }
                return false;
            }
            if (now < s_verifyAt) return false;
            if (s_verifyObj) { Object.Destroy(s_verifyObj); s_verifyObj = null; }
            s_verifyStep = 1; s_verifyAt = 0; s_verifyShotTaken = false;
            return false;
        }

        if (s_verifyStep == 1)
        {
            if (s_verifyAt == 0)
            {
                Surface best = null;
                float bestD = float.MaxValue;
                foreach (Surface s in Surface.All)
                {
                    if (!s || !s.isCell || !s.Renderer) continue;
                    float d = (s.Renderer.bounds.center - player.transform.position).sqrMagnitude;
                    if (d < bestD) { bestD = d; best = s; }
                }
                s_verifySurface = best;
                if (s_verifySurface)
                {
                    Vector3 ctr = s_verifySurface.Renderer.bounds.center;
                    NetSession.SendPing(new NetPing
                    {
                        senderUid = RemotePlayers.LocalUid,
                        targetUid = NetIds.Of(s_verifySurface.transform),
                        position = ctr,
                        localOffset = s_verifySurface.transform.InverseTransformPoint(ctr),
                        label = "CELL",
                    }, s_verifySurface.transform);
                }
                s_verifyAt = now + 0.30;
                s_verifyShotTaken = false;
            }
            if (s_verifySurface && s_verifySurface.Renderer)
            {
                Vector3 c = s_verifySurface.Renderer.bounds.center;
                main.transform.position = c - Vector3.forward * 38f + Vector3.up * 8f;
                main.transform.LookAt(c);
            }
            if (!s_verifyShotTaken)
            {
                if (now >= s_verifyAt)
                {
                    ScreenCapture.CaptureScreenshot(Path.GetFullPath("Temp/ClaudeShot_ping.png"));
                    s_verifyShotTaken = true;
                    s_verifyAt = now + 0.35;
                }
                return false;
            }
            if (now < s_verifyAt) return false;
            s_verifySurface = null;
            s_verifyStep = 2; s_verifyAt = 0; s_verifyShotTaken = false;
            return false;
        }

        if (s_verifyStep >= 2 && s_verifyStep <= 5)
        {
            if (!StepCurrentShots(main, player, vessel, 2, now)) return false;
            RestoreCamera();
            s_verifyStep = -1; s_verifyAt = 0; s_verifyShotTaken = false;
            return true;
        }

        RestoreCamera();
        return true;
    }

    static bool CurrentsShots(double now)
    {
        Camera main = Camera.main;
        VirusMovement player = Object.FindAnyObjectByType<VirusMovement>();
        Vessel vessel = Vessel.Active;
        if (!main || !player || !vessel) return false;
        TakeOverCamera(main);
        if (s_verifyStep < 0) { s_verifyStep = 0; s_verifyAt = 0; s_verifyShotTaken = false; }
        if (!StepCurrentShots(main, player, vessel, 0, now)) return false;
        RestoreCamera();
        s_verifyStep = -1; s_verifyAt = 0; s_verifyShotTaken = false;
        return true;
    }

    static bool StepCurrentShots(Camera main, VirusMovement player, Vessel vessel, int baseStep, double now)
    {
        int sub = s_verifyStep - baseStep;
        if (sub == 0 || sub == 1)
        {
            bool inside = sub == 1;
            if (s_verifyAt == 0) { s_verifyAt = now + 0.45; s_verifyShotTaken = false; }
            float camS = vessel.ToTube(player.transform.position).S;
            float rad = vessel.RadiusAt(camS);
            if (vessel.DebugStream(0, camS, rad, out Vector3 spine, out Vector3 tangent, out Vector3 outward)
                && vessel.DebugStream(0, camS + (inside ? 65f : 55f), rad, out Vector3 ahead, out _, out _))
            {
                main.transform.position = inside ? spine + outward * 4f : spine - outward * 88f - tangent * 35f;
                main.transform.LookAt(ahead);
            }
            if (!s_verifyShotTaken)
            {
                if (now >= s_verifyAt)
                {
                    ScreenCapture.CaptureScreenshot(Path.GetFullPath(inside ? "Temp/ClaudeShot_streamIn.png" : "Temp/ClaudeShot_streamOut.png"));
                    s_verifyShotTaken = true;
                    s_verifyAt = now + 0.35;
                }
                return false;
            }
            if (now < s_verifyAt) return false;
            s_verifyStep++; s_verifyAt = 0; s_verifyShotTaken = false;
            return false;
        }

        if (sub == 2 || sub == 3)
        {
            bool inside = sub == 3;
            if (s_verifyAt == 0) { s_verifyAt = now + 0.45; s_verifyShotTaken = false; }
            if (vessel.DebugVortex(0, out Vector3 vc, out Vector3 va, out float vCore, out _))
            {
                Vector3 vu = Vector3.Cross(va, Mathf.Abs(va.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
                Vector3 vw = Vector3.Cross(va, vu);
                float rMaj = vCore * 1.95f;
                if (inside)
                {
                    main.transform.position = vc + vu * rMaj;
                    main.transform.LookAt(vc + (vu * Mathf.Cos(0.36f) + vw * Mathf.Sin(0.36f)) * rMaj, va);
                }
                else
                {
                    main.transform.position = vc + va * 105f + vu * 125f;
                    main.transform.LookAt(vc);
                }
            }
            if (!s_verifyShotTaken)
            {
                if (now >= s_verifyAt)
                {
                    ScreenCapture.CaptureScreenshot(Path.GetFullPath(inside ? "Temp/ClaudeShot_vortexIn.png" : "Temp/ClaudeShot_vortexOut.png"));
                    s_verifyShotTaken = true;
                    s_verifyAt = now + (inside ? 0.45 : 0.35);
                }
                return false;
            }
            if (now < s_verifyAt) return false;
            if (!inside)
            {
                s_verifyStep++; s_verifyAt = 0; s_verifyShotTaken = false;
                return false;
            }
            return true;
        }
        return true;
    }

    static bool BreachShots(double now)
    {
        Camera main = Camera.main;
        VirusMovement player = Object.FindAnyObjectByType<VirusMovement>();
        Vessel vessel = Vessel.Active;
        if (!main || !player || !vessel || !vessel.WallSurface) return false;
        TakeOverCamera(main);
        if (s_verifyStep < 0) { s_verifyStep = 0; s_verifyAt = 0; s_verifyShotTaken = false; }

        Transform wt = vessel.WallSurface.transform;
        if (s_verifyStep == 0)
        {
            float s0 = vessel.ToTube(player.transform.position).S;
            vessel.EvalWallLocal(s0, 0.05f, out Vector3 locP, out Vector3 locN);
            Vector3 surfP = wt.TransformPoint(locP);
            Vector3 surfN = wt.TransformDirection(locN).normalized;
            if (s_verifyAt == 0)
            {
                if (player.IsGrounded) player.Organism.grounded.surface.Detach(Vector3.zero);
                vessel.ClearBreaches();
                vessel.EnsureWallColliderAt(surfP);
                Vector3 startPos = surfP + surfN * 7.5f;
                if (player.TryGetComponent(out Rigidbody prb))
                {
                    if (!prb.isKinematic) prb.linearVelocity = Vessel.FlowAt(startPos) - surfN * 14f;
                    prb.position = startPos;
                }
                player.transform.position = startPos;
                Physics.SyncTransforms();
                s_verifyAt = now + 4.5;
                s_verifyShotTaken = false;
            }
            if (!s_verifyShotTaken)
            {
                vessel.ProjectToWallLocal(wt.InverseTransformPoint(player.transform.position), out _, out _, out _, out Vector3 curLocN);
                Vector3 curN = wt.TransformDirection(curLocN).normalized;
                if (!player.IsGrounded)
                    VirusMovement.DebugMove = -curN;
                else
                {
                    if (s_verifyAt - now > 0.9) s_verifyAt = now + 0.9;
                    Vector3 up = player.Organism ? player.Organism.up : curN;
                    Vector3 fwd = Vector3.ProjectOnPlane(Vector3.Cross(vessel.Axis, player.transform.position - vessel.LoopCentre), up).normalized;
                    VirusMovement.DebugMove = fwd;
                }
                Vector3 upView = player.IsGrounded && player.Organism ? player.Organism.up : curN;
                Vector3 side = Vector3.Cross(upView, Vector3.Cross(vessel.Axis, player.transform.position - vessel.LoopCentre)).normalized;
                Vector3 back = Vector3.Cross(side, upView).normalized;
                main.transform.position = player.transform.position + back * 8.5f + side * 3.5f + upView * 3.6f;
                main.transform.LookAt(player.transform.position + upView * 0.5f, upView);
                if (now >= s_verifyAt)
                {
                    Surface surf = player.IsGrounded ? player.Organism.grounded.surface.nav.Surface : null;
                    string sName = surf ? surf.name : "-";
                    Debug.Log($"BreachVerify wall: grounded={player.IsGrounded} onWall={player.OnVesselWall} surf={sName}");
                    ScreenCapture.CaptureScreenshot(Path.GetFullPath("Temp/ClaudeShot_wall_landed.png"));
                    VirusMovement.DebugMove = Vector3.zero;
                    s_verifyShotTaken = true;
                    s_verifyAt = now + 0.35;
                }
                return false;
            }
            if (now < s_verifyAt) return false;
            s_verifyStep = 1; s_verifyAt = 0; s_verifyShotTaken = false;
            return false;
        }

        var bp = new Vector4[Vessel.BreachSlots];
        var bn = new Vector4[Vessel.BreachSlots];
        var bs = new Vector4[Vessel.BreachSlots];
        float breachR = SessionState.GetFloat(Key + ".breachR", 42f);
        float rScale = Mathf.Max(1f, breachR / 42f);

        if (s_verifyStep == 1 && s_verifyAt == 0)
        {
            if (player.IsGrounded) player.Organism.grounded.surface.Detach(Vector3.zero);
            float s0 = vessel.ToTube(player.transform.position).S;
            vessel.EvalWallLocal(s0, 0.05f, out Vector3 locP, out Vector3 locN);
            Vector3 surfP = wt.TransformPoint(locP);
            Vector3 surfN = wt.TransformDirection(locN).normalized;
            Vector3 safePos = surfP + surfN * Mathf.Max(180f, breachR * 3.2f);
            if (player.TryGetComponent(out Rigidbody prb))
            {
                if (!prb.isKinematic) prb.linearVelocity = Vector3.zero;
                prb.position = safePos;
            }
            player.transform.position = safePos;
            vessel.ClearBreaches();
            vessel.SpawnBreachAt(surfP, breachR);
            s_verifyAt = now + 12.0;
            s_verifyShotTaken = false;
        }
        else if ((s_verifyStep == 2 || s_verifyStep == 3) && s_verifyAt == 0)
        {
            s_verifyAt = now + (s_verifyStep == 2 ? 26.0 * rScale : 34.0 * rScale);
            s_verifyShotTaken = false;
        }

        int bc = vessel.FillBreachBuffers(bp, bn, bs);
        if (bc > 0)
        {
            int idx = 0;
            Vector3 bPos = bp[idx];
            Vector3 bNorm = ((Vector3)bn[idx]).normalized;
            Vector3 along = Vector3.ProjectOnPlane(Vector3.Cross(vessel.Axis, bPos - vessel.LoopCentre), bNorm).normalized;
            float camScale = Mathf.Max(1f, bp[idx].w / 42f);
            float standOff = (s_verifyStep == 3 ? 92f : 112f) * camScale;
            float alongBack = (s_verifyStep == 3 ? 28f : 42f) * camScale;
            main.transform.position = bPos + bNorm * standOff - along * alongBack;
            main.transform.LookAt(bPos - bNorm * 3f, along);
            Vector3 keepPlayer = main.transform.position - along * (30f * camScale);
            if (player.TryGetComponent(out Rigidbody prb) && !prb.isKinematic) prb.linearVelocity = Vessel.FlowAt(keepPlayer);
            player.transform.position = keepPlayer;

            bool ready = s_verifyStep == 1 ? bs[idx].x >= 0.98f && bs[idx].y >= 0.05f
                       : s_verifyStep == 2 ? bs[idx].y >= 0.52f
                       : bs[idx].y >= 0.99f && bs[idx].z >= 0.58f;
            if (!s_verifyShotTaken && (ready || now >= s_verifyAt))
            {
                float suck = vessel.BreachSuctionAt(bPos + bNorm * (35f * camScale)).magnitude;
                string tag = s_verifyStep == 1 ? "open" : s_verifyStep == 2 ? "clot" : "heal";
                Debug.Log($"BreachVerify {tag}: radius={bp[idx].w:F1} openR={bn[idx].w:F1} rup={bs[idx].x:F2} clot={bs[idx].y:F2} heal={bs[idx].z:F2} suck={suck:F1}");
                ScreenCapture.CaptureScreenshot(Path.GetFullPath($"Temp/ClaudeShot_breach_{tag}.png"));
                s_verifyShotTaken = true;
                s_verifyAt = now + (s_verifyStep == 3 ? 0.45 : 0.35);
                return false;
            }
        }
        else if (!s_verifyShotTaken && now >= s_verifyAt)
        {
            Debug.LogWarning($"BreachVerify step {s_verifyStep}: no active breach found");
            s_verifyShotTaken = true;
            s_verifyAt = now + 0.35;
            return false;
        }

        if (!s_verifyShotTaken || now < s_verifyAt) return false;
        if (s_verifyStep < 3)
        {
            s_verifyStep++; s_verifyAt = 0; s_verifyShotTaken = false;
            return false;
        }
        RestoreCamera();
        s_verifyStep = -1; s_verifyAt = 0; s_verifyShotTaken = false;
        return true;
    }

    static bool WallWalkShot(double now)
    {
        Camera main = Camera.main;
        VirusMovement player = Object.FindAnyObjectByType<VirusMovement>();
        Vessel vessel = Vessel.Active;
        if (!main || !player || !vessel || !vessel.WallSurface) return false;
        TakeOverCamera(main);
        Transform wt = vessel.WallSurface.transform;
        if (s_verifyStep < 0)
        {
            s_verifyStep = 0;
            s_verifyAt = now + 2.6;
            s_verifyShotTaken = false;
            if (player.IsGrounded) player.Organism.grounded.surface.Detach(Vector3.zero);
            vessel.ClearBreaches();
            float s0 = vessel.ToTube(player.transform.position).S;
            float bestS = s0, bestV = 0.06f, bestDot = float.MinValue;
            float minDot = float.MaxValue, valS = s0, valV = 0.06f;
            for (int ks = -4; ks <= 4; ks++)
            for (int kv = 1; kv <= 6; kv++)
            {
                float ss = s0 + ks * 28f, vv = kv * 0.02f;
                vessel.EvalWallLocal(ss, vv, out Vector3 lp, out _);
                Vector3 wp = wt.TransformPoint(lp);
                float rel = Vector3.Dot(wp - vessel.LoopCentre, (wp - vessel.LoopCentre).normalized);
                vessel.ProjectToWallLocal(lp, out _, out _, out Vector3 sp2, out Vector3 sn2);
                vessel.WorldToWallSV(wt.TransformPoint(sp2), out _, out _);
                // Prefer high/low relief variation near anchor.
                float hRel = lp.magnitude;
                if (hRel > bestDot) { bestDot = hRel; bestS = ss; bestV = vv; }
                if (hRel < minDot) { minDot = hRel; valS = ss; valV = vv; }
            }
            vessel.EvalWallLocal(bestS, bestV, out Vector3 locP, out Vector3 locN);
            Vector3 surfP = wt.TransformPoint(locP);
            Vector3 surfN = wt.TransformDirection(locN).normalized;
            vessel.EnsureWallColliderAt(surfP);
            Vector3 attachPos = surfP + surfN * 0.5f;
            player.transform.position = attachPos;
            if (player.TryGetComponent(out Rigidbody prb))
            {
                if (!prb.isKinematic) prb.linearVelocity = Vector3.zero;
                prb.position = attachPos;
            }
            player.Organism.grounded.surface.Land(surfP, vessel.WallSurface);
            Physics.SyncTransforms();
            vessel.EvalWallLocal(valS, valV, out Vector3 vLoc, out _);
            float hPeak = vessel.HeightAboveWall(player.transform.position);
            float hVal = vessel.HeightAboveWall(wt.TransformPoint(vLoc) + surfN * 0.5f);
            float hover = player.Organism.grounded.surface.nav.hoverHeight;
            Debug.Log($"BreachVerify wallwalk start: peakH={hPeak:F3} valH={hVal:F3} hover={hover:F3}");
        }

        Vector3 pPos = player.transform.position;
        Vector3 up = player.Organism ? player.Organism.up : Vector3.up;
        Vector3 along = Vector3.ProjectOnPlane(Vector3.Cross(vessel.Axis, pPos - vessel.LoopCentre), up).normalized;
        Vector3 across = Vector3.Cross(up, along).normalized;
        VirusMovement.DebugMove = (along * 0.65f + across * 0.76f).normalized;
        main.transform.position = pPos - along * 3.5f + across * 7.5f + up * 1.15f;
        main.transform.LookAt(pPos - up * 0.05f, up);

        if (!s_verifyShotTaken && now >= s_verifyAt)
        {
            float hNow = vessel.HeightAboveWall(pPos);
            float hover = player.Organism.grounded.surface.nav.hoverHeight;
            Debug.Log($"BreachVerify wallwalk: grounded={player.IsGrounded} onWall={player.OnVesselWall} HeightAboveWall={hNow:F3} hover={hover:F3}");
            ScreenCapture.CaptureScreenshot(Path.GetFullPath("Temp/ClaudeShot_wallwalk.png"));
            VirusMovement.DebugMove = Vector3.zero;
            s_verifyShotTaken = true;
            s_verifyAt = now + 0.35;
            return false;
        }
        if (!s_verifyShotTaken || now < s_verifyAt) return false;
        RestoreCamera();
        s_verifyStep = -1; s_verifyAt = 0; s_verifyShotTaken = false;
        return true;
    }
}

/// <summary>
/// Temp/ClaudeLegs.request: plays (if not playing), waits ("wait N" s, default 8), then drives the player
/// (VirusMovement.DebugMove): flies into the nearest cell (the landing), walks straight along it, sweeps through a
/// 120-degree turn, stops; meanwhile renders 16 frames through the main camera ("every S" s apart, default 0.3) into one
/// 4x4 contact sheet Temp/ClaudeLegs[_name].png ("name X"), then leaves play if it entered it. For judging leg motion
/// frame by frame without playing. "focus": a second on the cell, then focus mode (with "far": the sweep as you see it).
/// "emote N": a second on the cell, then emote N (Creatures/Emotes.cs), standing still. Through the main camera because leg walkers only simulate / draw on its screen.
/// Each frame also logs "LegShot frame N" (Editor.log): the organism's up against its transform's, the model's, the
/// ground's below and the main camera's (a leg / pose mismatch shows as a big angle).
/// </summary>
[InitializeOnLoad]
static class LegShot
{
    const string Request = "Temp/ClaudeLegs.request", Key = "LegShot.phase";
    const int Tiles = 16, Columns = 4, TileW = 480, TileH = 270;
    static double s_next, s_started, s_groundedAt; // static-ok: editor request timing, cleared when the request ends
    static int s_frame = -1;                      // static-ok: as above
    static Texture2D s_sheet;                     // static-ok: as above (destroyed at the end)
    static Vector3 s_walk;                        // static-ok: as above
    static bool s_stayArmed;                      // static-ok: true only in the domain where a mid-play request was read

    static LegShot()
    {
        if (!EditorApplication.isPlayingOrWillChangePlaymode) ClearState();
        EditorApplication.update += Update;
        EditorApplication.playModeStateChanged += state =>
        {
            if (state is PlayModeStateChange.ExitingPlayMode or PlayModeStateChange.EnteredEditMode) ClearState();
        };
    }

    internal static void ClearState()
    {
        VirusMovement.DebugMove = Vector3.zero;
        s_stayArmed = false;
        s_focusPressed = false;
        s_lastUp = Vector3.zero;
        s_cumTurn = 0f;
        s_turnFrame = -1;
        s_seg = "-";
        s_frame = -1;
        s_next = s_started = s_groundedAt = 0;
        if (s_smallChunk) { Object.DestroyImmediate(s_smallChunk.gameObject); s_smallChunk = null; }
        if (s_sheet) { Object.DestroyImmediate(s_sheet); s_sheet = null; }
        SessionState.EraseString(Key);
        SessionState.EraseFloat(Key + ".wait");
        SessionState.EraseFloat(Key + ".every");
        SessionState.EraseString(Key + ".file");
        SessionState.EraseBool(Key + ".far");
        SessionState.EraseBool(Key + ".focus");
        SessionState.EraseBool(Key + ".small");
        SessionState.EraseInt(Key + ".emote");
    }

    static void Update()
    {
        if (File.Exists(Request) && !EditorApplication.isCompiling)
        {
            string ask = File.ReadAllText(Request);
            File.Delete(Request);
            ShotRequest.ClearState();
            ClearState();
            Match wait = Regex.Match(ask, @"wait\s+([\d.]+)"), name = Regex.Match(ask, @"name\s+(\w+)"), every = Regex.Match(ask, @"every\s+([\d.]+)");
            bool stay = EditorApplication.isPlaying;
            s_stayArmed = stay;
            SessionState.SetString(Key, stay ? "stay" : "exit");
            SessionState.SetFloat(Key + ".wait", wait.Success ? float.Parse(wait.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 8f);
            SessionState.SetFloat(Key + ".every", every.Success ? float.Parse(every.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0.3f);
            SessionState.SetString(Key + ".file", name.Success ? $"Temp/ClaudeLegs_{name.Groups[1].Value}.png" : "Temp/ClaudeLegs.png");
            SessionState.SetBool(Key + ".far", ask.Contains("far"));
            SessionState.SetBool(Key + ".focus", ask.Contains("focus"));
            SessionState.SetBool(Key + ".small", ask.Contains("small"));
            Match emote = Regex.Match(ask, @"emote\s+(\d+)");
            SessionState.SetInt(Key + ".emote", emote.Success ? int.Parse(emote.Groups[1].Value) : 0);
            if (!stay) EditorRequests.Play();
            return;
        }
        string phase = SessionState.GetString(Key, "");
        if (phase == "" || !EditorApplication.isPlaying) return;
        if (phase == "stay" && !s_stayArmed) { ClearState(); return; }
        if (phase == "exit" && s_next == 0 && !SessionState.GetBool("Viral.Automated", false)) { ClearState(); return; }
        Application.runInBackground = true; // an unfocused editor runs no play-mode frames
        double now = EditorApplication.timeSinceStartup;
        if (s_next == 0) { s_next = now + SessionState.GetFloat(Key + ".wait", 8f); return; }
        VirusMovement player = Object.FindAnyObjectByType<VirusMovement>();
        if (now < s_next && s_frame < 0) return;
        if (!player) { Finish(phase); return; }
        if (s_frame < 0)
        {
            s_sheet = new Texture2D(TileW * Columns, TileH * (Tiles / Columns), TextureFormat.RGB24, false);
            s_frame = 0;
            s_started = now;
        }
        Drive(player, now);
        if (now < s_next) return;
        Shoot(s_frame);
        s_frame++;
        s_next = now + SessionState.GetFloat(Key + ".every", 0.3f);
        if (s_frame >= Tiles)
        {
            File.WriteAllBytes(Path.GetFullPath(SessionState.GetString(Key + ".file", "Temp/ClaudeLegs.png")), s_sheet.EncodeToPNG());
            Finish(phase);
        }
    }

    // In the air: toward the nearest cell. On it: straight for 1.2 s, then the heading sweeps 120 degrees over 1.5 s, then still.
    static bool s_focusPressed; // static-ok: editor test sequencing, reset per request
    static Vector3 s_lastUp;    // static-ok: editor test telemetry, reset per request
    static float s_cumTurn;     // static-ok: as above
    static int s_turnFrame = -1; // static-ok: as above
    static string s_seg = "-";  // static-ok: as above
    static ResourceChunk s_smallChunk; // static-ok: temporary standalone chunk for small-orbit test, destroyed in Finish

    static void Drive(VirusMovement player, double now)
    {
        Organism o = player.Organism;
        if (SessionState.GetBool(Key + ".small", false))
        {
            bool onTestChunk = s_smallChunk && player.IsGrounded && o.Surface == s_smallChunk.transform;
            if (!onTestChunk)
            {
                if (player.IsGrounded) o.grounded.surface.Detach(Vector3.zero);
                if (!s_smallChunk)
                {
                    Vector3 safePos = player.transform.position + Vector3.up * 12f;
                    Vessel vessel = Vessel.Active;
                    if (vessel && vessel.WallSurface)
                    {
                        Transform wt = vessel.WallSurface.Space;
                        float s0 = vessel.ToTube(player.transform.position).S;
                        vessel.EvalWallLocal(s0, 0.05f, out Vector3 locP, out Vector3 locN);
                        Vector3 surfP = wt.TransformPoint(locP);
                        Vector3 surfN = wt.TransformDirection(locN).normalized;
                        safePos = surfP + surfN * vessel.RadiusAt(s0);
                    }
                    Vector3 playerPos = safePos + Vector3.up * 3f;
                    if (o.Rb && !o.Rb.isKinematic)
                    {
                        o.Rb.linearVelocity = Vector3.zero;
                        o.Rb.position = playerPos;
                    }
                    player.transform.position = playerPos;

                    ResourceChunk template = null;
                    foreach (ResourceChunk chunk in ResourceField.All)
                    {
                        if (!chunk) continue;
                        if (chunk.shape == ChunkMesh.Shape.Lumpy) { template = chunk; break; }
                        if (!template) template = chunk;
                    }
                    if (template)
                    {
                        GameObject go = Object.Instantiate(template.gameObject, safePos, Quaternion.identity);
                        if (go.TryGetComponent(out WorldEntity we)) Object.DestroyImmediate(we);
                        s_smallChunk = go.GetComponent<ResourceChunk>();
                        s_smallChunk.Resize(2.0f);
                        s_smallChunk.Place(safePos);
                    }
                }
                if (s_smallChunk)
                {
                    Surface s = s_smallChunk.GetComponent<Surface>();
                    if (s && s.Sdf != null && s.Sdf.Ready && s.Map != null && s.Map.Ready)
                    {
                        Physics.SyncTransforms();
                        if (o.grounded.surface.Land(s_smallChunk.Centre + Vector3.up * (s_smallChunk.CurrentRadius + 0.5f), s))
                        {
                            o.Rotate(1f);
                            if (Camera.main && Camera.main.transform.parent && Camera.main.GetComponentInParent<UniversalCamera>())
                            {
                                Camera.main.transform.localPosition = Vector3.zero;
                                Camera.main.transform.localRotation = Quaternion.identity;
                            }
                            if (player.cameraRigs != null)
                                foreach (UniversalCamera r in player.cameraRigs)
                                    if (r) r.SetMode("Grounded", snap: true);
                        }
                    }
                }
                VirusMovement.DebugMove = Vector3.zero;
                s_groundedAt = 0;
                s_seg = "-";
                return;
            }
            Vector3 up = o.up;
            if (s_groundedAt == 0)
            {
                s_groundedAt = now;
                s_lastUp = up;
                s_cumTurn = 0f;
                s_turnFrame = Time.frameCount;
            }
            else if (s_turnFrame != Time.frameCount)
            {
                s_turnFrame = Time.frameCount;
                if (s_lastUp.sqrMagnitude > 0.5f) s_cumTurn += Vector3.Angle(s_lastUp, up);
                s_lastUp = up;
            }
            float st = (float)(now - s_groundedAt);
            Transform cam = Camera.main ? Camera.main.transform : player.transform;
            Vector3 forward = Vector3.ProjectOnPlane(cam.forward, up);
            if (forward.sqrMagnitude < 1e-4f) forward = Vector3.ProjectOnPlane(cam.up, up);
            forward.Normalize();
            Vector3 right = Vector3.ProjectOnPlane(cam.right, up);
            right = right.sqrMagnitude > 1e-4f ? right.normalized : Vector3.Cross(up, forward).normalized;
            if (st < 1.2f) { s_seg = "W"; VirusMovement.DebugMove = forward; }
            else if (st < 2.3f) { s_seg = "D"; VirusMovement.DebugMove = right; }
            else if (st < 3.4f) { s_seg = "S"; VirusMovement.DebugMove = -forward; }
            else { s_seg = "idle"; VirusMovement.DebugMove = Vector3.zero; }
            return;
        }
        if (!player.IsGrounded)
        {
            Surface best = null;
            float bestD = float.MaxValue;
            foreach (Surface s in Surface.All)
            {
                if (!s || !s.isCell || !s.Renderer) continue;
                float d = (s.Renderer.bounds.center - player.transform.position).sqrMagnitude;
                if (d < bestD) { bestD = d; best = s; }
            }
            VirusMovement.DebugMove = best ? (best.Renderer.bounds.center - player.transform.position).normalized : Vector3.zero;
            s_groundedAt = 0;
            return;
        }
        Vector3 n = o.up;
        if (s_groundedAt == 0)
        {
            s_groundedAt = now;
            s_walk = Vector3.ProjectOnPlane(Camera.main ? Camera.main.transform.forward : player.transform.forward, n).normalized;
        }
        float t = (float)(now - s_groundedAt);
        int emoteId = SessionState.GetInt(Key + ".emote", 0);
        if (emoteId > 0) // "emote N": a second on the cell, then emote N, standing still
        {
            if (t > 1f && !s_focusPressed) { o.PlayEmote(emoteId); s_focusPressed = true; }
            VirusMovement.DebugMove = Vector3.zero;
            return;
        }
        if (SessionState.GetBool(Key + ".focus", false)) // "focus": a second on the cell, then into focus mode (the sweep), still
        {
            if (t > 1f && !s_focusPressed) { player.EnterFocusMode(); s_focusPressed = true; }
            VirusMovement.DebugMove = Vector3.zero;
            return;
        }
        float turn = Mathf.Clamp01((t - 1.2f) / 1.5f) * 120f;
        Vector3 dir = Quaternion.AngleAxis(turn, n) * s_walk;
        VirusMovement.DebugMove = t < 3.4f ? Vector3.ProjectOnPlane(dir, n).normalized : Vector3.zero;
    }

    // One tile: a close camera (a copy of the main one) beside the player, looking at it ("far": the main camera's own
    // view). The legs still simulate: the player is on the main camera's screen, which walkers cull by.
    static void Shoot(int frame)
    {
        Camera main = Camera.main;
        VirusMovement player = Object.FindAnyObjectByType<VirusMovement>();
        if (!main || !player) return;
        var go = new GameObject("Claude Leg Camera") { hideFlags = HideFlags.HideAndDontSave };
        var cam = go.AddComponent<Camera>();
        cam.CopyFrom(main);
        var data = go.AddComponent<UniversalAdditionalCameraData>();
        if (main.TryGetComponent(out UniversalAdditionalCameraData mainData)) data.renderPostProcessing = mainData.renderPostProcessing;
        {
            // The frame's numbers (the Editor log): the organism's up against the body's and the surface's below.
            Organism d = player.Organism;
            Vector3 u = d ? d.up : Vector3.up;
            string ground = Physics.Raycast(player.transform.position + u * 0.5f, -u, out RaycastHit hit, 4f) ? $"{Vector3.Angle(u, hit.normal):F0}" : "-";
            UniversalCamera uc = main.GetComponentInParent<UniversalCamera>();
            string extra = SessionState.GetBool(Key + ".small", false)
                ? $", mode={(uc && uc.ActiveMode != null ? uc.ActiveMode.name : "-")}, seg={s_seg}, cumTurn={s_cumTurn:F0} deg, boomElev={90f - Vector3.Angle(u, (main.transform.position - player.transform.position).normalized):F1} deg"
                : "";
            Debug.Log($"LegShot frame {frame}: state {(d && d.Current != null ? d.Current.GetType().Name : "-")}, up vs transform.up " +
                      $"{Vector3.Angle(u, player.transform.up):F0} deg, vs model up {(d && d.visual ? Vector3.Angle(u, d.visual.up) : -1f):F0}, " +
                      $"vs ground below {ground}, vs main camera up {Vector3.Angle(u, main.transform.up):F0}{extra}");
        }
        if (!SessionState.GetBool(Key + ".far", false))
        {
            Organism o = player.Organism;
            Vector3 up = o ? o.up : Vector3.up, at = player.transform.position;
            Vector3 side = Vector3.ProjectOnPlane(main.transform.right, up).normalized;
            Vector3 back = Vector3.ProjectOnPlane(-main.transform.forward, up).normalized;
            Vector3 from = at + side * 3.2f + back * 2.2f + up * 1.8f;
            go.transform.SetPositionAndRotation(from, Quaternion.LookRotation(at - from, up));
            cam.fieldOfView = 45f;
        }
        var rt = new RenderTexture(TileW, TileH, 24, RenderTextureFormat.ARGB32);
        cam.targetTexture = rt;
        cam.aspect = (float)TileW / TileH;
        cam.Render();
        RenderTexture.active = rt;
        int col = frame % Columns, row = Tiles / Columns - 1 - frame / Columns; // first frame top left
        s_sheet.ReadPixels(new Rect(0, 0, TileW, TileH), col * TileW, row * TileH);
        s_sheet.Apply();
        RenderTexture.active = null;
        cam.targetTexture = null;
        Object.DestroyImmediate(go);
        rt.Release();
        Object.DestroyImmediate(rt);
    }

    static void Finish(string phase)
    {
        ClearState();
        if (phase == "exit") EditorApplication.isPlaying = false;
    }
}
