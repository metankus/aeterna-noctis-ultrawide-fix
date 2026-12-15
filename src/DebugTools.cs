using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using MoreMountains.CorgiEngine;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UltrawideFix
{
    // Test commands for checking every kind of screen (Debug=1 only, never in normal play).
    // Commands are written into ultrawide_cmd.txt in the game folder, one per line; the file is run
    // each time it is saved (checked every half second), so test scripts need no key presses:
    //   room <Scene> [entry]     go to a room through the game's own LevelManager.GotoLevel (the
    //                            game autosaves on every room change, like a normal door)
    //   boss <Scene> <0-3>       Boss Rush arena with BossDifficulty Easy/Normal/Hard/Mythic,
    //                            the way the game's TestBossRush does it
    //   waitroom [timeout]       wait until the room from "room"/"boss" is loaded, plus 3 s
    //   wait <seconds>           wait (real time)
    //   find <text>              log active objects whose name contains the text, with positions
    //   comp <GameClass>         log active objects with that component (EnableDialog, DialogueZone...)
    //   cam                      log the game camera's view in world units, FOV and every ProCamera2D
    //                            extension with its settings (ContentFitter, zoom triggers...). Run it
    //                            in the same room with the mod on and off: the view HEIGHT must be
    //                            the same, only the width larger (a smaller height = the camera
    //                            zooms in to fit a small room, as players reported for the Garibaldi
    //                            arena when ultrawide was forced in 2021)
    //   near <name> [dx] [dy]    move the player next to the first active object with that name
    //                            (into an NPC's EnableDialog trigger = the dialogue starts by itself)
    //   pos <x> <y> / move <dx> <dy>   move the player to a world position / by an offset
    //   hp <hearts>              set the player's health (low-HP HUD); kill = the game's own death
    //   shot <name>              in-engine screenshot to ultrawide_shots\<name>.png
    //   log <text>               marker line in ultrawide_log.txt
    // Everything that touches game classes is in methods (no fields of game types), so if an update
    // changes them only these commands fail, with a log line.
    // Enabled=0 + Debug=1: no fixes at all, only the commands, so vanilla shots for A/B comparisons
    // are taken with the same scripts.
    public sealed class DebugOnlyBehaviour : MonoBehaviour
    {
        // the test scripts wait for these lines (launch_to_game.ps1, wait_log.ps1)
        void Awake() { SceneManager.sceneLoaded += (s, m) => Log.Info("scene loaded: " + s.name); }

        void Update()
        {
            try { DebugTools.Update(); } catch (Exception e) { Log.Error("debug", e); }
        }
    }

    public static class DebugTools
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static string cmdPath, shotDir;
        static DateTime cmdTime;
        static float nextCheck, waitUntil, waitRoomUntil = -1f, roomSettleUntil = -1f;
        static string waitRoom, lastRoom;
        static readonly Queue<string> pending = new Queue<string>();

        public static void Update()
        {
            if (cmdPath == null)
            {
                cmdPath = Path.Combine(Entry.GameDir, "ultrawide_cmd.txt");
                shotDir = Path.Combine(Entry.GameDir, "ultrawide_shots");
                cmdTime = File.Exists(cmdPath) ? File.GetLastWriteTimeUtc(cmdPath) : DateTime.MinValue;   // don't rerun an old file
                Log.Info("debug commands: write them into " + Path.GetFileName(cmdPath));
            }
            float now = Time.realtimeSinceStartup;
            if (now >= nextCheck)
            {
                nextCheck = now + 0.5f;
                var t = File.Exists(cmdPath) ? File.GetLastWriteTimeUtc(cmdPath) : DateTime.MinValue;
                if (t != cmdTime)
                {
                    cmdTime = t;
                    if (t != DateTime.MinValue)
                    {
                        string[] lines;
                        try { lines = File.ReadAllLines(cmdPath); }
                        catch (IOException) { cmdTime = DateTime.MinValue; return; }   // still being written: next check
                        foreach (var l in lines)
                        {
                            var s = l.Trim();
                            if (s.Length > 0 && s[0] != ';' && s[0] != '#') pending.Enqueue(s);
                        }
                    }
                }
            }
            while (pending.Count > 0)
            {
                if (now < waitUntil) return;
                if (waitRoom != null && !RoomReady(now)) return;
                var line = pending.Dequeue();
                try { Run(line); }
                catch (Exception e) { Log.Info("cmd " + line + " -> ERROR " + e.GetType().Name + ": " + e.Message); }
            }
        }

        static bool RoomReady(float now)
        {
            if (now > waitRoomUntil)
            {
                Log.Info("cmd waitroom " + waitRoom + " -> timeout (active scene " + SceneManager.GetActiveScene().name + ")");
                waitRoom = null; roomSettleUntil = -1f;
                return true;
            }
            if (roomSettleUntil < 0f)
            {
                bool loaded = false, loading = false;
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var s = SceneManager.GetSceneAt(i);
                    if (s.name == waitRoom && s.isLoaded) loaded = true;
                    if (s.name == "LoadingScene") loading = true;
                }
                if (!loaded || loading || Player() == null) return false;
                roomSettleUntil = now + 3f;     // fade-in and camera settle
                return false;
            }
            if (now < roomSettleUntil) return false;
            Log.Info("cmd waitroom " + waitRoom + " -> ready");
            waitRoom = null; roomSettleUntil = -1f;
            return true;
        }

        static void Run(string line)
        {
            var a = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            string cmd = a[0].ToLowerInvariant(), result;
            switch (cmd)
            {
                case "wait": waitUntil = Time.realtimeSinceStartup + Num(a, 1, 1f); result = "ok"; break;
                case "waitroom":
                    if (lastRoom == null) { result = "no room requested"; break; }
                    waitRoom = lastRoom; roomSettleUntil = -1f;
                    waitRoomUntil = Time.realtimeSinceStartup + Num(a, 1, 40f);
                    result = "waiting for " + lastRoom; break;
                case "room": result = GoRoom(Arg(a, 1), a.Length > 2 ? (int)Num(a, 2, 0f) : -1, -1); break;
                case "boss": result = GoRoom(Arg(a, 1), -1, (int)Num(a, 2, 1f)); break;
                case "find": result = Find(Rest(line, 1)); break;
                case "comp": result = FindComponents(Arg(a, 1)); break;
                case "cam": result = CamInfo(); break;
                case "near": result = Near(Arg(a, 1), Num(a, 2, 0f), Num(a, 3, 0f)); break;
                case "pos": result = MoveTo(new Vector2(Num(a, 1, 0f), Num(a, 2, 0f)), "position"); break;
                case "move": result = MoveBy(Num(a, 1, 0f), Num(a, 2, 0f)); break;
                case "hp": result = SetHearts((int)Num(a, 1, 1f)); break;
                case "kill": result = Kill(); break;
                case "shot": result = Shot(Arg(a, 1)); break;
                case "log": result = Rest(line, 1); break;
                default: result = "unknown command"; break;
            }
            Log.Info("cmd " + line + " -> " + result);
        }

        static string Arg(string[] a, int i) { return i < a.Length ? a[i] : ""; }
        static string Rest(string line, int skip)
        {
            var parts = line.Split(new[] { ' ', '\t' }, skip + 1, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > skip ? parts[skip] : "";
        }
        static float Num(string[] a, int i, float def)
        {
            float v;
            return i < a.Length && float.TryParse(a[i], NumberStyles.Float, Inv, out v) ? v : def;
        }
        static string V(Vector3 p) { return p.x.ToString("0.##", Inv) + "," + p.y.ToString("0.##", Inv); }

        // FindObjectOfType, not the game's Singleton.Instance: that one creates a new LevelManager /
        // GameManager when there is none (main menu).
        static Character Player()
        {
            var lm = UnityEngine.Object.FindObjectOfType<LevelManager>();
            if (lm == null || lm.Players == null) return null;
            foreach (var c in lm.Players) if (c != null && c.isActiveAndEnabled) return c;
            return null;
        }

        static string GoRoom(string scene, int entry, int bossDifficulty)
        {
            if (scene.Length == 0) return "scene name missing";
            var lm = UnityEngine.Object.FindObjectOfType<LevelManager>();
            if (lm == null) return "no LevelManager (load a save first)";
            var gm = UnityEngine.Object.FindObjectOfType<GameManager>();
            if (gm != null && entry >= 0) gm.StorePointsOfEntry(scene, entry, Character.FacingDirections.Right);
            if (gm != null && bossDifficulty >= 0) gm.BossDifficulty = (BossDifficulty)Mathf.Clamp(bossDifficulty, 0, 3);
            lastRoom = scene;
            lm.GotoLevel(scene);
            return "going from " + SceneManager.GetActiveScene().name + (entry >= 0 ? " (entry " + entry + ")" : "")
                   + (bossDifficulty >= 0 ? " (boss difficulty " + (BossDifficulty)Mathf.Clamp(bossDifficulty, 0, 3) + ")" : "");
        }

        static string Find(string text)
        {
            if (text.Length == 0) return "text missing";
            var p = Player();
            int n = 0;
            var sb = new System.Text.StringBuilder();
            foreach (var t in UnityEngine.Object.FindObjectsOfType<Transform>())
            {
                if (t.name.IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (++n > 40) continue;
                sb.Append("\n  ").Append(UltrawideBehaviour.PathOf(t)).Append(" @ ").Append(V(t.position));
                if (p != null) sb.Append(" dist ").Append(Vector2.Distance(t.position, p.transform.position).ToString("0.#", Inv));
            }
            return n + " found" + (n > 40 ? " (first 40)" : "") + sb;
        }

        // e.g. "comp EnableDialog" (NPC dialogue triggers), "comp DialogueZone", "comp FinishLevel"
        static string FindComponents(string typeName)
        {
            if (typeName.Length == 0) return "class name missing";
            var type = GameTypes.Find(typeName);
            if (type == null || !typeof(Component).IsAssignableFrom(type)) return "no component class " + typeName;
            var p = Player();
            int n = 0;
            var sb = new System.Text.StringBuilder();
            foreach (var o in UnityEngine.Object.FindObjectsOfType(type))
            {
                var t = ((Component)o).transform;
                if (++n > 40) continue;
                sb.Append("\n  ").Append(UltrawideBehaviour.PathOf(t)).Append(" @ ").Append(V(t.position));
                if (p != null) sb.Append(" dist ").Append(Vector2.Distance(t.position, p.transform.position).ToString("0.#", Inv));
            }
            return n + " found" + (n > 40 ? " (first 40)" : "") + sb;
        }

        static string CamInfo()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("scene ").Append(SceneManager.GetActiveScene().name).Append(", screen ").Append(Screen.width).Append('x').Append(Screen.height);
            if (!Com.LuisPedroFonseca.ProCamera2D.ProCamera2D.Exists) return sb.Append(", no ProCamera2D").ToString();
            var pc = Com.LuisPedroFonseca.ProCamera2D.ProCamera2D.Instance;
            var view = pc.ScreenSizeInWorldCoordinates;
            var cam = pc.GameCamera;
            sb.Append(", view ").Append(view.x.ToString("0.###", Inv)).Append(" x ").Append(view.y.ToString("0.###", Inv));
            if (cam != null)
                sb.Append(", ").Append(cam.orthographic ? "ortho " + cam.orthographicSize.ToString("0.###", Inv) : "fov " + cam.fieldOfView.ToString("0.###", Inv))
                  .Append(" z ").Append(cam.transform.position.z.ToString("0.##", Inv)).Append(" rect ").Append(cam.rect)
                  .Append(" pos ").Append(V(cam.transform.position));
            foreach (var c in pc.GetComponents<MonoBehaviour>())
            {
                if (c == null || c == pc) continue;
                var t = c.GetType();
                if (t.Namespace == null || t.Namespace.IndexOf("ProCamera2D", StringComparison.Ordinal) < 0) continue;
                sb.Append("\n  ").Append(t.Name).Append(c.enabled ? " on" : " off").Append(':');
                foreach (var f in t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                {
                    var ft = f.FieldType;
                    if (!(ft.IsPrimitive || ft.IsEnum || ft == typeof(Vector2))) continue;
                    var v = f.GetValue(c);
                    sb.Append(' ').Append(f.Name).Append('=').Append(v is float ? ((float)v).ToString("0.###", Inv) : Convert.ToString(v, Inv));
                }
            }
            sb.Append("\n  real view ").Append(RoomEdges.ViewW.ToString("0.###", Inv)).Append(" x ").Append(RoomEdges.ViewH.ToString("0.###", Inv))
              .Append(", edges cut ").Append(RoomEdges.CutLeft).Append("/").Append(RoomEdges.CutRight).Append(" px");
            foreach (var z in UnityEngine.Object.FindObjectsOfType<Com.LuisPedroFonseca.ProCamera2D.ProCamera2DTriggerZoom>())
                sb.Append("\n  TriggerZoom ").Append(UltrawideBehaviour.PathOf(z.transform)).Append(" @ ").Append(V(z.transform.position));
            return sb.ToString();
        }

        static string Near(string name, float dx, float dy)
        {
            if (name.Length == 0) return "name missing";
            Transform best = null;
            foreach (var t in UnityEngine.Object.FindObjectsOfType<Transform>())
                if (string.Equals(t.name, name, StringComparison.OrdinalIgnoreCase)) { best = t; break; }
            if (best == null)
                foreach (var t in UnityEngine.Object.FindObjectsOfType<Transform>())
                    if (t.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) { best = t; break; }
            if (best == null) return "no active object named " + name;
            var target = (Vector2)best.position + new Vector2(dx, dy);
            return MoveTo(target, UltrawideBehaviour.PathOf(best));
        }

        static string MoveBy(float dx, float dy)
        {
            var p = Player();
            if (p == null) return "no player";
            return MoveTo((Vector2)p.transform.position + new Vector2(dx, dy), "offset");
        }

        static string MoveTo(Vector2 target, string what)
        {
            var p = Player();
            if (p == null) return "no player";
            var from = p.transform.position;
            var ctrl = p.GetComponent<CorgiController>();
            if (ctrl != null) ctrl.SetTransformPosition(target);
            else p.transform.position = new Vector3(target.x, target.y, from.z);
            return "player " + V(from) + " -> " + V(p.transform.position) + " (" + what + ")";
        }

        static string SetHearts(int hearts)
        {
            var p = Player();
            if (p == null) return "no player";
            var hc = p.GetComponent<HealthController>();
            if (hc == null) return "no HealthController on the player";
            var h = p.GetComponent<Health>();
            string before = h == null ? "?" : h.CurrentHealth + "/" + h.MaximumHealth;
            hc.SetCurrentHealth(Mathf.Max(1, hearts));
            return "health " + before + " -> " + Mathf.Max(1, hearts);
        }

        static string Kill()
        {
            var p = Player();
            if (p == null) return "no player";
            var lm = UnityEngine.Object.FindObjectOfType<LevelManager>();
            if (lm == null) return "no LevelManager";
            lm.KillPlayer(p);
            return "player killed";
        }

        static string Shot(string name)
        {
            if (name.Length == 0) name = DateTime.Now.ToString("HHmmss", Inv);
            foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
            Directory.CreateDirectory(shotDir);
            var path = Path.Combine(shotDir, name + ".png");
            ScreenCapture.CaptureScreenshot(path);
            return Path.GetFileName(shotDir) + "\\" + name + ".png (" + Screen.width + "x" + Screen.height + ")";
        }
    }
}
