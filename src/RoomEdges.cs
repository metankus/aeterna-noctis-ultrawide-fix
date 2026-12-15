using System;
using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace UltrawideFix
{
    // Keeps the wide view inside the room (1.1.0).
    //
    // The game camera is a perspective ProCamera2D camera. Its Numeric Boundaries stop the camera at
    // the room edges using ProCamera2D's idea of the view size. Several game scripts zoom the camera
    // without telling ProCamera2D: MMCameraZoom changes the field of view (MMFeedbacks, e.g. the
    // throne and other feedback zooms), CameraValuesZone moves the camera along z, Timeline tracks.
    // After such a zoom-out the boundaries still use the old, smaller view, so the camera can show
    // what lies outside the room. At 16:9 the level art mostly hides it; the wider view shows the sky,
    // mountains and outer walls (user report 2026-12-09, after getting up from a throne).
    //
    // 1. Mask: right before the canvases are drawn (after every camera script has run this frame) the
    //    real view at the gameplay plane is computed from the camera's actual z / field of view, and
    //    every screen column showing world past the room edges is covered with black - unless a
    //    16:9 screen would show it there too (the game's own look is kept). Black bars on a
    //    screen-space overlay canvas below all game canvases: HUD, prompts and menus stay on top.
    // 2. Rooms narrower than the wide view: Numeric Boundaries zooms the camera IN until the room
    //    fills the screen width, which on a wider screen means less to see vertically than in the
    //    original game (players who forced 21:9 lost sight of the ceiling spikes in the Garibaldi
    //    arena). Its size rule is replaced by the same rule computed for a 16:9 screen (vanilla view
    //    height), the camera is centred on the room and the mask blacks out the sides.
    public sealed class RoomEdges
    {
        const float Aspect169 = 16f / 9f;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static string F(float f) { return f.ToString("0.##", Inv); }

        // what the camera really shows this frame (gameplay plane); Audit reads it
        public static float ViewW, ViewH, CamX;
        public static int CutLeft, CutRight;

        readonly Feature feature = new Feature("edges");
        readonly bool ok;
        readonly Type pcType, nbType;
        readonly FieldInfo pcInstance, pcCamera, pcSizeOverriders;
        readonly PropertyInfo pcScreenSize;
        readonly MethodInfo pcUpdateScreenSize, pcAddSizeOverrider, pcRemoveSizeOverrider;
        readonly object easeDefault;
        readonly Func<object, bool> nbUse, nbUseL, nbUseR, nbUseT, nbUseB;
        readonly Func<object, float> nbL, nbR, nbT, nbB;

        Component pc, nb, nbRemoved;
        Camera cam;
        Transform camT;
        IList overriders;
        Canvas canvas;
        RectTransform barL, barR;
        int barW = -1;
        string lastNarrowKey = "", lastMaskKey = "";
        int maskLogged, sceneLines;
        string lineScene = "";

        // at most 6 lines per scene and 200 per session (animated boundaries change every frame)
        bool MayLog()
        {
            string sc = SceneManager.GetActiveScene().name;
            if (sc != lineScene) { lineScene = sc; sceneLines = 0; }
            if (sceneLines >= 6 || maskLogged >= 200) return false;
            sceneLines++; maskLogged++;
            return true;
        }

        public RoomEdges()
        {
            pcType = GameTypes.ProCamera2D;
            nbType = GameTypes.Find("Com.LuisPedroFonseca.ProCamera2D.ProCamera2DNumericBoundaries");
            const BindingFlags I = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags S = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            try
            {
                if (pcType == null || nbType == null) { Log.Info("room edges: off (ProCamera2D classes missing)"); return; }
                pcInstance = pcType.GetField("_instance", S);
                pcCamera = pcType.GetField("GameCamera", I);
                pcSizeOverriders = pcType.GetField("_sizeOverriders", I);
                pcScreenSize = pcType.GetProperty("ScreenSizeInWorldCoordinates", I);
                pcUpdateScreenSize = pcType.GetMethod("UpdateScreenSize", I);
                pcAddSizeOverrider = pcType.GetMethod("AddSizeOverrider", I);
                pcRemoveSizeOverrider = pcType.GetMethod("RemoveSizeOverrider", I);
                nbUse = Getter<bool>(nbType, "UseNumericBoundaries");
                nbUseL = Getter<bool>(nbType, "UseLeftBoundary");
                nbUseR = Getter<bool>(nbType, "UseRightBoundary");
                nbUseT = Getter<bool>(nbType, "UseTopBoundary");
                nbUseB = Getter<bool>(nbType, "UseBottomBoundary");
                nbL = Getter<float>(nbType, "LeftBoundary");
                nbR = Getter<float>(nbType, "RightBoundary");
                nbT = Getter<float>(nbType, "TopBoundary");
                nbB = Getter<float>(nbType, "BottomBoundary");
                var ps = pcUpdateScreenSize == null ? null : pcUpdateScreenSize.GetParameters();
                if (ps != null && ps.Length == 3 && ps[2].ParameterType.IsEnum) easeDefault = Enum.ToObject(ps[2].ParameterType, 0);
                ok = pcInstance != null && pcCamera != null && pcScreenSize != null && nbL != null && nbR != null
                     && nbUse != null && nbUseL != null && nbUseR != null;
                Log.Info("room edges: " + (ok ? "on" : "off (ProCamera2D fields not found)")
                         + (ok && (easeDefault == null || pcSizeOverriders == null || pcRemoveSizeOverrider == null || nbT == null || nbUseT == null)
                            ? " (narrow-room view height keeping off: members not found)" : ""));
            }
            catch (Exception e) { ok = false; Log.Error("room edges init", e); }
            if (ok) Canvas.willRenderCanvases += OnWillRenderCanvases;
        }

        static Func<object, T> Getter<T>(Type t, string field)
        {
            var f = t.GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f == null || f.FieldType != typeof(T)) return null;
            try
            {
                var o = Expression.Parameter(typeof(object), "o");
                return Expression.Lambda<Func<object, T>>(Expression.Field(Expression.Convert(o, t), f), o).Compile();
            }
            catch (Exception) { return o => (T)f.GetValue(o); }
        }

        // Canvas.willRenderCanvases: after all Update/LateUpdate/coroutines of the frame, right before
        // the canvases and cameras are drawn - the camera's final state for this frame.
        void OnWillRenderCanvases()
        {
            if (feature.Off) { Hide(); return; }
            try { feature.Test(); Tick(); feature.Ok(); }
            catch (Exception e) { Hide(); feature.Fail(e); }
        }

        void Tick()
        {
            CutLeft = CutRight = 0;
            var inst = pcInstance.GetValue(null) as Component;
            if (inst == null || !UltrawideBehaviour.Wide) { RestoreOverrider(); Hide(); return; }
            if (!ReferenceEquals(inst, pc) || cam == null)
            {
                pc = inst;
                cam = pcCamera.GetValue(pc) as Camera;
                camT = pc.transform;
                nb = pc.GetComponent(nbType);
                nbRemoved = null;
                overriders = pcSizeOverriders == null ? null : pcSizeOverriders.GetValue(pc) as IList;
            }
            if (cam == null || !cam.isActiveAndEnabled || cam.targetTexture != null) { Hide(); return; }

            bool bounded = nb != null && ((Behaviour)nb).enabled && nbUse(nb);
            bool useL = bounded && nbUseL(nb), useR = bounded && nbUseR(nb);
            float left = useL ? nbL(nb) : float.NegativeInfinity, right = useR ? nbR(nb) : float.PositiveInfinity;
            NarrowRoomSize(bounded, useL, useR, left, right);   // may move the camera along z

            // real view at the gameplay plane (z = 0 of the camera's parent: ProCamera2D's own reference)
            var lp = camT.localPosition;
            float halfH = cam.orthographic ? cam.orthographicSize
                        : Mathf.Abs(lp.z) * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            float halfW = halfH * cam.aspect;
            if (!(halfH > 0.01f) || float.IsInfinity(halfW) || float.IsNaN(lp.x)) { Hide(); return; }
            ViewW = halfW * 2f; ViewH = halfH * 2f; CamX = lp.x;
            if (keepHeight) CentreInNarrowRoom(useL, useR, left, right, ref lp, halfH, halfW);

            // columns past the room edges, unless a 16:9 screen shows them too
            float half169 = halfH * Aspect169;
            float allowL = Mathf.Min(left, lp.x - half169), allowR = Mathf.Max(right, lp.x + half169);
            int sw = Screen.width;
            float pxPerUnit = sw / Mathf.Max(0.0001f, ViewW);
            float viewL = lp.x - halfW, viewR = lp.x + halfW;
            int cl = useL && allowL > viewL ? Mathf.CeilToInt((allowL - viewL) * pxPerUnit) : 0;
            int cr = useR && allowR < viewR ? Mathf.CeilToInt((viewR - allowR) * pxPerUnit) : 0;
            CutLeft = Mathf.Clamp(cl, 0, sw); CutRight = Mathf.Clamp(cr, 0, sw);
            if (CutLeft + CutRight == 0) { Hide(); return; }
            Show(CutLeft, CutRight);
            LogMask(left, right, halfH);
        }

        bool keepHeight;

        // Rooms narrower than the wide view: vanilla view height (Numeric Boundaries' size rule for a
        // 16:9 screen), camera centred, sides masked.
        void NarrowRoomSize(bool bounded, bool useL, bool useR, float left, float right)
        {
            keepHeight = false;
            if (nb == null || overriders == null || pcRemoveSizeOverrider == null || pcAddSizeOverrider == null
                || easeDefault == null || pcUpdateScreenSize == null || nbT == null || nbUseT == null || nbUseB == null || nbB == null) return;
            if (!bounded) { RestoreOverrider(); return; }
            keepHeight = true;
            // take Numeric Boundaries' own size rule out (it uses the wide aspect), apply it for 16:9
            if (overriders.Contains(nb))
            {
                pcRemoveSizeOverrider.Invoke(pc, new object[] { nb });
                nbRemoved = nb;
                Log.Info("room edges: Numeric Boundaries size rule replaced by its 16:9 version (" + SceneManager.GetActiveScene().name + ")");
            }
            var size = (Vector2)pcScreenSize.GetValue(pc, null);
            float cur = size.y * 0.5f, want = cur;
            float bw = right - left;
            if (useL && useR && want * Aspect169 * 2f > bw) want = bw / Aspect169 * 0.5f;
            if (nbUseT(nb) && nbUseB(nb))
            {
                float bh = nbT(nb) - nbB(nb);
                if (want * 2f > bh) want = bh * 0.5f;
            }
            // never a degenerate size (boundaries are briefly odd while a room loads or the player
            // respawns): a camera at z = 0 or a NaN size could take the renderer down
            if (want < cur - 0.0005f)
            {
                if (float.IsNaN(want) || float.IsInfinity(want) || want < 1f || float.IsNaN(cur))
                {
                    if (MayLog()) Log.Info("room edges: size rule skipped, odd values: size " + F(cur) + " -> " + F(want) + " (room " + F(left) + ".." + F(right) + ")");
                    return;
                }
                pcUpdateScreenSize.Invoke(pc, new object[] { want, 0f, easeDefault });
                if (MayLog()) Log.Info("room edges: size " + F(cur) + " -> " + F(want) + " (room " + F(left) + ".." + F(right) + ", 16:9 rule)");
            }
        }

        // Centre the camera on a room narrower than the view (the boundaries would push it against
        // one edge); written before drawing, ProCamera2D re-clamps from there next frame.
        void CentreInNarrowRoom(bool useL, bool useR, float left, float right, ref Vector3 lp, float halfH, float halfW)
        {
            float bw = right - left;
            if (useL && useR && bw > 1f && bw < halfW * 2f - 0.001f && !float.IsNaN(halfW) && !float.IsInfinity(bw))
            {
                float mid = (left + right) * 0.5f;
                if (Mathf.Abs(lp.x - mid) > 0.0001f) { lp.x = mid; camT.localPosition = lp; CamX = mid; }
                string key = SceneManager.GetActiveScene().name + " " + F(left) + ".." + F(right);
                if (key != lastNarrowKey && MayLog())
                {
                    lastNarrowKey = key;
                    Log.Info("room edges: narrow room " + key + " width " + F(bw) + " < view " + F(halfW * 2f)
                             + " (16:9 view " + F(halfH * 2f * Aspect169) + ", height " + F(halfH * 2f) + "): centred, sides black");
                }
            }
        }

        void RestoreOverrider()
        {
            if (nbRemoved == null) return;
            var n = nbRemoved; nbRemoved = null;
            if (pc == null || n == null || overriders == null || overriders.Contains(n)) return;
            pcAddSizeOverrider.Invoke(pc, new object[] { n });
            Log.Info("room edges: Numeric Boundaries size rule restored");
        }

        void LogMask(float left, float right, float halfH)
        {
            // one line per scene / boundaries / zoom level, at most 200 per session
            string key = SceneManager.GetActiveScene().name + " " + F(left) + ".." + F(right) + " h" + (halfH * 2f).ToString("0", Inv);
            if (key == lastMaskKey || !MayLog()) return;
            lastMaskKey = key;
            var size = (Vector2)pcScreenSize.GetValue(pc, null);
            Log.Info("room edges: black past the room " + key + " cut " + CutLeft + "/" + CutRight + " px; real view "
                     + F(ViewW) + " x " + F(ViewH) + " (ProCamera2D thinks " + F(size.x) + " x " + F(size.y) + ")"
                     + " fov " + F(cam.fieldOfView) + " z " + F(camT.localPosition.z) + " cam x " + F(CamX));
        }

        void Show(int l, int r)
        {
            if (canvas == null || !canvas.enabled) return;     // switched on in LateTick
            int sw = Screen.width;
            if (barW != sw + 4)
            {
                barW = sw + 4;
                barL.sizeDelta = new Vector2(barW, 0f);
                barR.sizeDelta = new Vector2(barW, 0f);
            }
            // only positions change per frame: no mesh rebuild
            barL.anchoredPosition = new Vector2(l, 0f);
            barR.anchoredPosition = new Vector2(-r, 0f);
        }

        // bars parked off screen; the canvas stays enabled in gameplay so a bar never waits a frame for a rebuild
        void Hide()
        {
            if (canvas == null || !canvas.enabled) return;
            barL.anchoredPosition = Vector2.zero;
            barR.anchoredPosition = Vector2.zero;
        }

        // Canvas creation and enabling happen here, in LateUpdate - never inside Canvas.willRenderCanvases,
        // where Unity is walking its canvas list (a native crash once happened right after a respawn
        // while the canvas was switched on in that callback, 2026-12-15).
        public void LateTick()
        {
            bool on = ok && !feature.Off && UltrawideBehaviour.Wide && pcInstance.GetValue(null) as Component != null;
            if (on && canvas == null) Build();
            if (canvas != null && canvas.enabled != on)
            {
                if (!on) { barL.anchoredPosition = Vector2.zero; barR.anchoredPosition = Vector2.zero; }
                canvas.enabled = on;
            }
        }

        void Build()
        {
            var go = new GameObject("UltrawideRoomEdges");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = -32000;           // below every game canvas (HUD 9999, prompts 1002)
            canvas.pixelPerfect = false;
            barL = Bar(go.transform, "Left", 0f, 1f);
            barR = Bar(go.transform, "Right", 1f, 0f);
            Log.Info("room edges: black edge canvas created");
        }

        static RectTransform Bar(Transform parent, string name, float anchorX, float pivotX)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var img = go.AddComponent<Image>();
            img.color = Color.black;
            img.raycastTarget = false;              // never eats clicks
            var rt = img.rectTransform;
            rt.anchorMin = new Vector2(anchorX, 0f);
            rt.anchorMax = new Vector2(anchorX, 1f);
            rt.pivot = new Vector2(pivotX, 0.5f);
            return rt;
        }
    }
}
