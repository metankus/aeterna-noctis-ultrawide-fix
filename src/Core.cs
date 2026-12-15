using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

[assembly: System.Reflection.AssemblyVersion("1.1.0.0")]
[assembly: System.Reflection.AssemblyTitle("Aeterna Noctis Ultrawide Fix")]

namespace UltrawideFix
{
    public enum HudMode { Edges, Between, Center }

    public sealed class Config
    {
        public bool Enabled = true;
        public HudMode Hud = HudMode.Between;
        public float HudAspect;             // 0 = full screen width
        public bool ForceNativeResolution = true;
        public bool Log = true;
        public bool Debug;                  // F10 dump, extra logging
        public bool DumpWorld;              // dumps also list scene objects with renderers
        public string Simulate = "";        // Debug only, tests the update protection: "missing:KingMaskHUD fail:ui"
        readonly Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static Config Load(string path)
        {
            var c = new Config();
            if (!File.Exists(path)) return c;
            string section = "";
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                if (line[0] == '[') { section = line.Trim('[', ']').Trim(); continue; }
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                c.values[section + "." + line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            c.Enabled = c.Bool("Ultrawide.Enabled", true);
            var hud = c.Str("Ultrawide.Hud", "between").ToLowerInvariant();
            c.Hud = hud.StartsWith("center") || hud.StartsWith("centre") || hud == "default" ? HudMode.Center
                  : hud.StartsWith("edge") ? HudMode.Edges : HudMode.Between;
            c.HudAspect = ParseAspect(c.Str("Ultrawide.HudAspect", "0"));
            c.ForceNativeResolution = c.Bool("Ultrawide.ForceNativeAspect", true);
            c.Log = c.Bool("Debug.Log", true);
            c.Debug = c.Bool("Debug.Debug", false);
            c.DumpWorld = c.Bool("Debug.DumpWorld", false);
            c.Simulate = c.Debug ? c.Str("Debug.Simulate", "") : "";
            return c;
        }

        public string Str(string key, string def) { string v; return values.TryGetValue(key, out v) ? v : def; }
        public bool Bool(string key, bool def)
        {
            var v = Str(key, def ? "1" : "0").ToLowerInvariant();
            return v == "1" || v == "true" || v == "yes" || v == "on";
        }

        static float ParseAspect(string s)
        {
            s = s.Trim();
            int sep = s.IndexOfAny(new[] { ':', 'x', '/' });
            float a, b;
            if (sep > 0 && float.TryParse(s.Substring(0, sep), NumberStyles.Float, CultureInfo.InvariantCulture, out a)
                && float.TryParse(s.Substring(sep + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out b) && b > 0)
                return a / b;
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out a) ? a : 0f;
        }
    }

    public static class Log
    {
        static string path;
        static bool enabled;

        public static void Init(string file, bool on) { path = file; enabled = on; }

        public static void Info(string msg)
        {
            if (!enabled || path == null) return;
            try
            {
                using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                using (var w = new StreamWriter(fs, new UTF8Encoding(false)))
                    w.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " [f" + Time.frameCount + "] " + msg);
            }
            catch { }
        }

        // An error that repeats every frame (e.g. after a game update) must not flood the log: the
        // first three are written in full, then one line per minute with the count.
        static readonly Dictionary<string, int> errorCount = new Dictionary<string, int>();
        static readonly Dictionary<string, float> errorNext = new Dictionary<string, float>();

        public static void Error(string what, Exception e)
        {
            int n;
            errorCount.TryGetValue(what, out n);
            errorCount[what] = ++n;
            if (n <= 3)
            {
                Info("ERROR " + what + ": " + e);
                if (n == 3) Info("ERROR " + what + ": repeating; from now on one line per minute");
                return;
            }
            float now = Time.realtimeSinceStartup, next;
            if (errorNext.TryGetValue(what, out next) && now < next) return;
            errorNext[what] = now + 60f;
            Info("ERROR " + what + " (" + n + " so far): " + e.GetType().Name + ": " + e.Message);
        }
    }

    // A part of the mod that runs every frame. If it fails on every frame for 30 seconds (an error
    // that a game update made permanent, not a moment during loading), it is switched off for the
    // session, so a broken part never costs time every frame; the rest of the mod and the game
    // keep running.
    public sealed class Feature
    {
        readonly string name;
        readonly bool simulateFail;
        int failsInRow;
        float firstFail;
        public bool Off { get; private set; }

        public Feature(string name)
        {
            this.name = name;
            simulateFail = Entry.Cfg != null && Entry.Cfg.Simulate.IndexOf("fail:" + name, StringComparison.OrdinalIgnoreCase) >= 0;
            if (simulateFail) Log.Info(name + ": will fail on every frame (Debug.Simulate)");
        }

        // Debug.Simulate "fail:<name>": throws like a part broken by a game update would.
        public void Test() { if (simulateFail) throw new InvalidOperationException("simulated failure of " + name + " (Debug.Simulate)"); }

        public void Ok() { failsInRow = 0; }

        public void Fail(Exception e)
        {
            Log.Error(name, e);
            if (Off) return;
            float now = Time.realtimeSinceStartup;
            if (failsInRow++ == 0) firstFail = now;
            if (failsInRow < 300 || now - firstFail < 30f) return;
            Off = true;
            Log.Info("ERROR " + name + ": failed on every frame for " + (int)(now - firstFail) + " s, switched off until the game restarts");
        }
    }

    // Game classes the mod works with, looked up by name: if an update renames or removes one, only
    // the part that needs it stops (logged once) instead of the whole mod failing to load.
    public static class GameTypes
    {
        public static readonly Type ScrFixedAspectRatio = Find("ScrFixedAspectRatio");
        public static readonly Type ViewportAspectRatio = Find("ViewportAspectRatio", "game before 3.15");
        public static readonly Type ProCamera2D = Find("Com.LuisPedroFonseca.ProCamera2D.ProCamera2D");
        public static readonly Type KingMaskHUD = Find("KingMaskHUD");
        public static readonly Type KingCopyBossHUD = Find("KingCopyBossHUD");

        static System.Reflection.Assembly game;

        public static Type Find(string fullName, string whyMissing = null)
        {
            if (Entry.Cfg != null && Entry.Cfg.Simulate.IndexOf("missing:" + fullName, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Log.Info("game class " + fullName + " treated as missing (Debug.Simulate)");
                return null;
            }
            if (game == null)
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    if (a.GetName().Name == "Assembly-CSharp") { game = a; break; }
                // The mod may start before the game's scripts are loaded: load them by name.
                if (game == null)
                    try { game = System.Reflection.Assembly.Load("Assembly-CSharp"); }
                    catch (Exception e) { Log.Error("load Assembly-CSharp", e); }
            }
            var t = game == null ? null : game.GetType(fullName, false);
            if (t == null)
                Log.Info("game class " + fullName + " not found (" + (whyMissing ?? "the part of the mod that needs it is off") + ")");
            return t;
        }
    }

    public static class Entry
    {
        public static Config Cfg;
        public static string GameDir;
        public static string IniPath;
        static bool started;
        static DateTime iniTime;
        static float nextIniCheck;

        // HUD settings can be changed while the game runs: the ini is checked every two seconds.
        public static bool ReloadIfChanged()
        {
            if (Time.unscaledTime < nextIniCheck) return false;
            nextIniCheck = Time.unscaledTime + 2f;
            try
            {
                var t = File.Exists(IniPath) ? File.GetLastWriteTimeUtc(IniPath) : DateTime.MinValue;
                if (t == iniTime) return false;
                iniTime = t;
                var c = Config.Load(IniPath);
                Cfg.Hud = c.Hud;
                Cfg.HudAspect = c.HudAspect;
                Log.Info("ultrawide.ini reloaded: hud=" + Cfg.Hud + " hudAspect=" + Cfg.HudAspect.ToString(CultureInfo.InvariantCulture));
                return true;
            }
            catch (Exception e) { Log.Error("reload ini", e); return false; }
        }

        // Called once by the native loader (version.dll) on the main thread.
        public static void Init()
        {
            if (started) return;
            started = true;
            GameDir = Path.GetDirectoryName(Application.dataPath);
            IniPath = Path.Combine(GameDir, "ultrawide.ini");
            Cfg = Config.Load(IniPath);
            iniTime = File.Exists(IniPath) ? File.GetLastWriteTimeUtc(IniPath) : DateTime.MinValue;
            Log.Init(Path.Combine(GameDir, "ultrawide_log.txt"), Cfg.Log);
            Log.Info("UltrawideFix " + typeof(Entry).Assembly.GetName().Version + " | Unity " + Application.unityVersion
                     + " | game " + Application.version + " | enabled=" + Cfg.Enabled + " hud=" + Cfg.Hud
                     + " hudAspect=" + Cfg.HudAspect.ToString(CultureInfo.InvariantCulture));
            // Enabled=0 with Debug=1: the game stays vanilla, only the test commands run (A/B shots).
            if (!Cfg.Enabled && !Cfg.Debug) return;
            try
            {
                var go = new GameObject("UltrawideFix");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.hideFlags = HideFlags.HideAndDontSave;
                if (Cfg.Enabled) go.AddComponent<UltrawideBehaviour>();
                else { go.AddComponent<DebugOnlyBehaviour>(); Log.Info("mod off (Enabled=0): only the debug commands run"); }
            }
            catch (Exception e) { Log.Error("Init", e); }
        }
    }
}
