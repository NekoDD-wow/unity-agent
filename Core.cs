using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;

// Universal in-process agent for Mono Unity games.
// Loaded by UnityAgent.dll (Doorstop entry) after Assembly-CSharp appears.
//
// Why in-process: an unfocused Unity player ignores every external input path.
// PostMessage is dropped, real mouse_event is ignored while the window is in the
// background, and Cursor.lockState can only be changed from managed code. So the
// only way to drive a Unity game without stealing focus is from inside it.
//
// Files (all under <game>\BepInEx\plugins\UnityAgent\):
//   cmd.txt  one command per line, executed then deleted
//   rt.txt   runtime log
//   door.txt loader log
//   shot.png in-process screenshots
public static class UnityAgent
{
    static string dir;
    static string cmdFile;
    static int frame;
    static bool installed;
    // 0 = auto: release the cursor only while the window is unfocused, hand the
    //           game's own lock back when it regains focus.
    // 1 = free: force CursorLockMode.None every frame. Breaks games whose own
    //           virtual cursor is driven from the locked state.
    // 2 = off : never touch cursor state.
    static int cursorMode = 0;
    static bool origReady;
    static CursorLockMode origLock = CursorLockMode.Locked;

    // Application.isFocused lies on some players (it kept reporting true while the
    // window was in the background), so ask Win32 who actually owns the foreground.
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern uint GetCurrentProcessId();

    static bool ForegroundIsMine()
    {
        try
        {
            IntPtr h = GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            return pid == GetCurrentProcessId();
        }
        catch { return true; }
    }
    static int clicks;
    static int shots;

    public static void Log(string m)
    {
        try
        {
            if (dir == null)
                dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BepInEx", "plugins", "UnityAgent");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "rt.txt"),
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + m + Environment.NewLine,
                new UTF8Encoding(false));
        }
        catch { }
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    public static void Init()
    {
        if (installed) return;
        installed = true;
        try
        {
            Log("init unity=" + Application.unityVersion + " product=" + Application.productName
                + " screen=" + Screen.width + "x" + Screen.height);
            try { Application.runInBackground = true; } catch { }
            Application.onBeforeRender += Tick;
            Log("hooked onBeforeRender");
            Resolve();
        }
        catch (Exception e) { Log("init failed: " + e); }
    }

    static void Resolve()
    {
        Log("hasEventSystem=" + (EventSystem.current != null));
        Canvas[] cs = UnityEngine.Object.FindObjectsOfType<Canvas>();
        Log("canvases=" + cs.Length);
    }

    static void Tick()
    {
        frame++;
        ApplyCursorPolicy();
        if (dragNow != null) StepDrag();
        if (frame % 4 == 0) Poll();
    }

    // The game sets its own cursor policy at scene load (usually Locked, so it can
    // drive a virtual cursor from raw deltas). Overriding it unconditionally makes
    // that virtual cursor stop tracking the mouse. So: observe the game's chosen
    // state first, release the cursor only while the window is in the background,
    // and put the original state back when it regains focus.
    static void ApplyCursorPolicy()
    {
        try
        {
            if (!origReady)
            {
                if (frame == 45)
                {
                    origLock = Cursor.lockState;
                    origReady = true;
                    Log("cursor original=" + origLock + " visible=" + Cursor.visible);
                }
                return;
            }
            if (cursorMode == 2) return;

            bool focused = ForegroundIsMine();

            if (cursorMode == 1 || !focused)
            {
                if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
                if (!Cursor.visible) Cursor.visible = true;
            }
            else
            {
                if (Cursor.lockState != origLock) Cursor.lockState = origLock;
            }
        }
        catch { }
    }

    // ---------------- drag state machine ----------------
    // UGUI drag must span frames: StandaloneInputModule only promotes a press
    // to a drag after the pointer has moved past EventSystem.pixelDragThreshold
    // on a later frame. Firing down/beginDrag/drag/endDrag/up inside one frame
    // makes Slider, ScrollRect and most custom drag handlers do nothing.

    class DragOp
    {
        public float x0, y0, x1, y1;
        public int step, steps;
        public PointerEventData ped;
        public GameObject pressTarget;
        public GameObject dragTarget;
        public bool began;
    }

    static DragOp dragNow;

    static void StartDrag(float x0, float y0, float x1, float y1, int steps)
    {
        if (steps < 4) steps = 4;
        if (steps > 600) steps = 600;
        PointerEventData ped = BuildPointer(x0, y0);
        if (ped == null) { Log("drag: no EventSystem"); return; }
        EventSystem es = EventSystem.current;
        List<RaycastResult> hits = new List<RaycastResult>();
        es.RaycastAll(ped, hits);
        if (hits.Count == 0) { Log("drag: no hit at " + x0 + "," + y0); return; }
        GameObject press = hits[0].gameObject;
        GameObject dragTarget = ExecuteEvents.GetEventHandler<IDragHandler>(press);
        DragOp d = new DragOp();
        d.x0 = x0; d.y0 = y0; d.x1 = x1; d.y1 = y1;
        d.steps = steps; d.step = 0;
        d.ped = ped;
        d.pressTarget = press;
        d.dragTarget = dragTarget;
        dragNow = d;
        ped.pressPosition = ped.position;
        ped.pointerPress = press;
        ped.pointerDrag = dragTarget;
        Log("drag start " + x0 + "," + y0 + " -> " + x1 + "," + y1
            + " steps=" + steps
            + " press=" + press.name
            + " dragTarget=" + (dragTarget == null ? "<none>" : dragTarget.name)
            + " threshold=" + es.pixelDragThreshold);
        ExecuteEvents.Execute(press, ped, ExecuteEvents.pointerEnterHandler);
        ExecuteEvents.Execute(press, ped, ExecuteEvents.pointerDownHandler);
    }

    static void StepDrag()
    {
        DragOp d = dragNow;
        EventSystem es = EventSystem.current;
        if (es == null) { Log("drag abort: no EventSystem"); dragNow = null; return; }

        float t = (float)d.step / (float)d.steps;
        if (t > 1f) t = 1f;
        float cx = d.x0 + (d.x1 - d.x0) * t;
        float cy = d.y0 + (d.y1 - d.y0) * t;
        Vector2 pos = new Vector2(cx, Screen.height - cy);
        d.ped.delta = pos - d.ped.position;
        d.ped.position = pos;

        if (d.step > 0)
        {
            if (!d.began && d.dragTarget != null
                && Vector2.Distance(d.ped.position, d.ped.pressPosition) >= es.pixelDragThreshold)
            {
                d.began = true;
                d.ped.dragging = true;
                ExecuteEvents.Execute(d.dragTarget, d.ped, ExecuteEvents.beginDragHandler);
                Log("drag begin at step " + d.step);
            }
            if (d.began) ExecuteEvents.Execute(d.dragTarget, d.ped, ExecuteEvents.dragHandler);
        }

        if (d.step >= d.steps)
        {
            if (d.began)
            {
                ExecuteEvents.Execute(d.dragTarget, d.ped, ExecuteEvents.endDragHandler);
                d.ped.dragging = false;
            }
            ExecuteEvents.Execute(d.pressTarget, d.ped, ExecuteEvents.pointerUpHandler);
            if (!d.began) ExecuteEvents.Execute(d.pressTarget, d.ped, ExecuteEvents.pointerClickHandler);
            ExecuteEvents.Execute(d.pressTarget, d.ped, ExecuteEvents.pointerExitHandler);
            Log("drag done began=" + d.began);
            dragNow = null;
            return;
        }
        d.step++;
    }

    // ---------------- command channel ----------------

    static void Poll()
    {
        try
        {
            if (dir == null)
                dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BepInEx", "plugins", "UnityAgent");
            if (cmdFile == null) cmdFile = Path.Combine(dir, "cmd.txt");
            if (!File.Exists(cmdFile)) return;
            string[] lines = File.ReadAllLines(cmdFile);
            File.Delete(cmdFile);
            if (lines == null) return;
            for (int i = 0; i < lines.Length; i++) Exec(lines[i]);
        }
        catch (Exception e) { Log("cmd err " + e.Message); }
    }

    static void Exec(string line)
    {
        if (line == null) return;
        line = line.Trim();
        if (line.Length == 0 || line.StartsWith("#")) return;
        string[] p = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (p.Length == 0) return;
        string op = p[0].ToLowerInvariant();
        try
        {
            if (op == "click" && p.Length >= 3)
                DoClick(F(p[1]), F(p[2]));
            else if (op == "down" && p.Length >= 3)
                DoPointer(F(p[1]), F(p[2]), 1);
            else if (op == "up" && p.Length >= 3)
                DoPointer(F(p[1]), F(p[2]), 2);
            else if (op == "drag" && p.Length >= 5)
                StartDrag(F(p[1]), F(p[2]), F(p[3]), F(p[4]), p.Length >= 6 ? int.Parse(p[5]) : 20);
            else if (op == "scroll" && p.Length >= 4)
                DoScroll(F(p[1]), F(p[2]), F(p[3]));
            else if (op == "btn" && p.Length >= 2)
                DoButton(line.Substring(3).Trim());
            else if (op == "rects")
                DumpRects();
            else if (op == "refl" && p.Length >= 2)
                Reflect(p[1], p.Length >= 3 ? p[2] : "");
            else if (op == "dump")
                DumpUI();
            else if (op == "shot")
                Shot(p.Length >= 2 ? p[1] : "shot");
            else if (op == "size")
                Log("size screen=" + Screen.width + "x" + Screen.height + " full=" + Screen.fullScreen
                    + " dpi=" + Screen.dpi + " time=" + Time.time.ToString("0.0") + " frame=" + frame);
            else if (op == "cursor")
                CursorCmd(p.Length >= 2 ? p[1].ToLowerInvariant() : "state");
            else if (op == "log")
                Log("CMD " + line);
            else
                Log("unknown cmd: " + line);
        }
        catch (Exception e) { Log("exec '" + line + "' failed: " + e.Message); }
    }

    static float F(string s)
    {
        return float.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
    }

    static void CursorCmd(string mode)
    {
        if (mode == "free")
        {
            cursorMode = 1;
            try { Cursor.lockState = CursorLockMode.None; Cursor.visible = true; } catch { }
            Log("cursor mode=FREE (always unlocked; games with a virtual cursor may stop tracking)");
        }
        else if (mode == "auto")
        {
            cursorMode = 0;
            Log("cursor mode=AUTO (unlock while unfocused, restore " + origLock + " on focus)");
        }
        else if (mode == "off" || mode == "lock")
        {
            cursorMode = 2;
            Log("cursor mode=OFF (never touch cursor state)");
        }
        else
        {
            string ls = "?";
            string ms = "?";
            bool vis = false;
            bool foc = false;
            try
            {
                ls = Cursor.lockState.ToString();
                vis = Cursor.visible;
                foc = ForegroundIsMine();
                ms = cursorMode == 0 ? "auto" : (cursorMode == 1 ? "free" : "off");
            }
            catch { }
            Log("cursor mode=" + ms + " lockState=" + ls + " visible=" + vis
                + " focused=" + foc + " original=" + origLock + " captured=" + origReady);
        }
    }

    // ---------------- input ----------------

    static PointerEventData BuildPointer(float x, float y)
    {
        EventSystem es = EventSystem.current;
        if (es == null) return null;
        PointerEventData ped = new PointerEventData(es);
        // caller passes top-left origin screen pixels; Unity wants bottom-left
        Vector2 pos = new Vector2(x, Screen.height - y);
        ped.position = pos;
        ped.pressPosition = pos;
        ped.button = PointerEventData.InputButton.Left;
        ped.clickCount = 1;
        return ped;
    }

    static GameObject Hit(PointerEventData ped)
    {
        if (ped == null) return null;
        List<RaycastResult> hits = new List<RaycastResult>();
        EventSystem.current.RaycastAll(ped, hits);
        if (hits.Count == 0) return null;
        return hits[0].gameObject;
    }

    static string Names(GameObject go)
    {
        if (go == null) return "";
        Component[] cs2 = go.GetComponents<Component>();
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < cs2.Length; i++)
        {
            if (cs2[i] == null) { sb.Append("?, "); continue; }
            if (i > 0) sb.Append(", ");
            sb.Append(cs2[i].GetType().Name);
        }
        return sb.ToString();
    }

    // 反射列出某个类型的所有实例及其字段，用来还原游戏的内部状态（部位映射、
    // 好感度、阶段标记之类）。只读，不写任何东西。
    static string Describe(object v)
    {
        string s = DV(v, 3);
        if (s.Length > 500) s = s.Substring(0, 500) + "...";
        return s;
    }

    // Generic value printer: handles lists, nested objects and Unity references so a
    // single `refl SomeManager` can walk from a component into the plain objects it
    // owns (scenario state, hotspot tables, counters) which are otherwise invisible.
    static string DV(object v, int depth)
    {
        if (v == null) return "null";
        Type t = v.GetType();
        if (t.IsPrimitive || t.IsEnum || v is string) return v.ToString();
        // Unity value types (RectInt, Vector2Int, Color...) print usefully by themselves.
        if (t.IsValueType) return v.ToString();
        if (depth <= 0) return t.Name;

        System.Collections.IList list = v as System.Collections.IList;
        if (list != null)
        {
            StringBuilder lb = new StringBuilder();
            lb.Append(t.Name).Append("(").Append(list.Count).Append("){");
            int n = 0;
            foreach (object it in list)
            {
                if (n >= 6) { lb.Append(" ..."); break; }
                if (n > 0) lb.Append(" | ");
                lb.Append(DV(it, depth - 1));
                n++;
            }
            lb.Append("}");
            return lb.ToString();
        }

        if (v is UnityEngine.Object)
        {
            UnityEngine.Object uo = v as UnityEngine.Object;
            if (uo == null) return t.Name + ":<null>";
            ScriptableObject so = v as ScriptableObject;
            if (so == null || depth <= 0) return t.Name + ":" + uo.name;
            // ScriptableObject: fall through and print its fields. Hotspot tables and
            // scenario data normally live in assets, and their contents are the game.
        }

        StringBuilder sb = new StringBuilder();
        sb.Append(t.Name);
        System.Reflection.FieldInfo[] fs = t.GetFields(
            System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance);
        int shown = 0;
        for (int i = 0; i < fs.Length && shown < 16; i++)
        {
            object fv;
            try { fv = fs[i].GetValue(v); } catch { continue; }
            string name = fs[i].Name;
            if (name.StartsWith("m_")) continue;
            sb.Append(" ").Append(name).Append("=").Append(DV(fv, depth - 1));
            shown++;
        }
        return sb.ToString();
    }

    static object GetField(object o, string name)
    {
        if (o == null) return null;
        System.Reflection.FieldInfo[] fs = o.GetType().GetFields(
            System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance);
        for (int i = 0; i < fs.Length; i++)
            if (fs[i].Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                try { return fs[i].GetValue(o); } catch { return null; }
            }
        return null;
    }

    // The clickable regions of the current scene: name, guide text, and rect.
    // This is the "play logic" - every hot spot the game will react to.
    static void DumpRects()
    {
        try
        {
            GameObject gs = GameObject.Find("/GameScene");
            if (gs == null) { Log("rects: no /GameScene"); return; }
            Component[] cs = gs.GetComponents<Component>();
            object mgr = null;
            for (int i = 0; i < cs.Length && mgr == null; i++)
            {
                if (cs[i] == null) continue;
                if (cs[i].GetType().Name == "PointerRectManager") mgr = cs[i];
            }
            if (mgr == null) { Log("rects: PointerRectManager missing"); return; }

            object matches = GetField(mgr, "matches");
            System.Collections.IList ml = matches as System.Collections.IList;
            Log("rects: hover matches = " + (ml == null ? "?" : ml.Count.ToString()));
            if (ml != null)
                for (int i = 0; i < ml.Count; i++)
                    Log("  hover[" + i + "] " + Describe(ml[i]));

            object data = GetField(mgr, "sceneClickRectData");
            if (data == null) { Log("rects: no sceneClickRectData"); return; }
            object groups = GetField(data, "clickRectGroups");
            System.Collections.IList list = groups as System.Collections.IList;
            if (list == null) { Log("rects: no clickRectGroups"); return; }
            UnityEngine.Object uo = data as UnityEngine.Object;
            Log("rects: " + list.Count + " groups in " + (uo == null ? "?" : uo.name));
            for (int i = 0; i < list.Count; i++)
                Log("  [" + i + "] " + DV(list[i], 6));
        }
        catch (Exception e) { Log("rects failed: " + e.Message); }
    }

    static void Reflect(string typeName, string filter)
    {
        GameObject[] all = UnityEngine.Object.FindObjectsOfType<GameObject>();
        int n = 0;
        for (int i = 0; i < all.Length && n < 40; i++)
        {
            Component[] cs2 = all[i].GetComponents<Component>();
            for (int j = 0; j < cs2.Length; j++)
            {
                Component comp = cs2[j];
                if (comp == null) continue;
                string tn = comp.GetType().Name;
                if (tn.IndexOf(typeName, StringComparison.OrdinalIgnoreCase) < 0) continue;
                string path = "";
                try { path = PathOf(all[i].transform); } catch { }
                if (filter.Length > 0 && path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                n++;
                Log("OBJ " + path + " [" + tn + "]");
                System.Reflection.FieldInfo[] fs = comp.GetType().GetFields(
                    System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Instance);
                for (int k = 0; k < fs.Length; k++)
                {
                    string v = "?";
                    object o = null;
                    try
                    {
                        o = fs[k].GetValue(comp);
                        v = DV(o, 2);
                        if (v.Length > 260) v = v.Substring(0, 260) + "...";
                    }
                    catch { }
                    Log("   " + fs[k].Name + " = " + v);
                }
            }
        }
        Log("refl " + typeName + " found " + n);
    }

    static void DoClick(float x, float y)
    {
        PointerEventData ped = BuildPointer(x, y);
        if (ped == null) { Log("click: no EventSystem"); return; }
        List<RaycastResult> hits = new List<RaycastResult>();
        EventSystem.current.RaycastAll(ped, hits);
        Log("click " + x + "," + y + " hits=" + hits.Count);
        for (int i = 0; i < hits.Count && i < 8; i++)
        {
            try
            {
                Log("  hit[" + i + "] d=" + hits[i].depth + " " + PathOf(hits[i].gameObject.transform)
                    + " components=" + Names(hits[i].gameObject));
            }
            catch { }
        }
        if (hits.Count == 0) return;
        GameObject hitGo = hits[0].gameObject;

        // The topmost graphic is usually the label, not the control. ExecuteEvents
        // does not bubble, so dispatch to the nearest ancestor that implements the
        // interface - that is what StandaloneInputModule does with its eventHandler.
        GameObject pressGo = ExecuteEvents.GetEventHandler<IPointerDownHandler>(hitGo);
        if (pressGo == null) pressGo = hitGo;
        GameObject clickGo = ExecuteEvents.GetEventHandler<IPointerClickHandler>(hitGo);
        if (clickGo == null) clickGo = hitGo;

        ExecuteEvents.Execute(pressGo, ped, ExecuteEvents.pointerEnterHandler);
        ExecuteEvents.Execute(pressGo, ped, ExecuteEvents.pointerDownHandler);
        ExecuteEvents.Execute(pressGo, ped, ExecuteEvents.pointerUpHandler);
        ExecuteEvents.Execute(clickGo, ped, ExecuteEvents.pointerClickHandler);
        clicks++;
        Log("click done hit=" + hitGo.name + " press=" + pressGo.name
            + " click=" + clickGo.name + " (total " + clicks + ")");
    }

    static void DoPointer(float x, float y, int phase)
    {
        PointerEventData ped = BuildPointer(x, y);
        if (ped == null) { Log("pointer: no EventSystem"); return; }
        GameObject go = Hit(ped);
        if (go == null) { Log("pointer: no hit at " + x + "," + y); return; }
        if (phase == 1) ExecuteEvents.Execute(go, ped, ExecuteEvents.pointerDownHandler);
        else ExecuteEvents.Execute(go, ped, ExecuteEvents.pointerUpHandler);
        Log("pointer " + (phase == 1 ? "down" : "up") + " on " + go.name);
    }

    static void DoScroll(float x, float y, float amount)
    {
        PointerEventData ped = BuildPointer(x, y);
        if (ped == null) { Log("scroll: no EventSystem"); return; }
        ped.scrollDelta = new Vector2(0f, amount);
        GameObject go = Hit(ped);
        if (go == null) { Log("scroll: no hit at " + x + "," + y); return; }
        GameObject target = ExecuteEvents.GetEventHandler<IScrollHandler>(go);
        if (target == null) { Log("scroll: no IScrollHandler on " + go.name); return; }
        ExecuteEvents.Execute(target, ped, ExecuteEvents.scrollHandler);
        Log("scroll " + amount + " on " + target.name);
    }

    static void DoButton(string match)
    {
        Button[] bs = UnityEngine.Object.FindObjectsOfType<Button>();
        int n = 0;
        for (int i = 0; i < bs.Length; i++)
        {
            Button b = bs[i];
            if (b == null) continue;
            string path;
            try { path = PathOf(b.transform); } catch { continue; }
            if (path.IndexOf(match, StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (!b.isActiveAndEnabled) { Log("btn skip(inactive) " + path); continue; }
            if (!b.interactable) { Log("btn skip(disabled) " + path); continue; }
            try { b.onClick.Invoke(); n++; Log("btn invoke " + path); }
            catch (Exception e) { Log("btn err " + path + " " + e.Message); }
        }
        Log("btn '" + match + "' invoked " + n);
    }

    // ---------------- observation ----------------

    static string PathOf(Transform t)
    {
        StringBuilder sb = new StringBuilder();
        int guard = 0;
        while (t != null && guard++ < 64)
        {
            sb.Insert(0, "/" + t.name);
            t = t.parent;
        }
        return sb.ToString();
    }

    static void Shot(string name)
    {
        if (dir == null)
            dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BepInEx", "plugins", "UnityAgent");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, name + ".png");
        ScreenCapture.CaptureScreenshot(file);
        shots++;
        Log("shot -> " + file + " (" + Screen.width + "x" + Screen.height + ")");
    }

    static void DumpUI()
    {
        Canvas[] cs = UnityEngine.Object.FindObjectsOfType<Canvas>();
        Log("dump canvases=" + cs.Length + " screen=" + Screen.width + "x" + Screen.height
            + " eventSystem=" + (EventSystem.current != null));
        int total = 0;
        for (int c = 0; c < cs.Length; c++)
        {
            if (cs[c] == null) continue;
            Graphic[] gs = cs[c].GetComponentsInChildren<Graphic>(true);
            Log("-- canvas " + PathOf(cs[c].transform) + " sortOrder=" + cs[c].sortingOrder + " graphics=" + gs.Length);
            for (int i = 0; i < gs.Length && i < 400; i++)
            {
                Graphic g = gs[i];
                if (g == null) continue;
                try
                {
                    RectTransform rt = g.rectTransform;
                    if (rt == null) continue;
                    // World corners are the only sane coordinate source: for a Screen
                    // Space Overlay canvas they are screen pixels, so they survive any
                    // CanvasScaler factor. pos/size alone were misleading on scaled
                    // canvases (a 32x32 rect was really 96x96 on screen).
                    Vector3[] cn = new Vector3[4];
                    rt.GetWorldCorners(cn);
                    int rl = (int)cn[0].x;
                    int rr = (int)cn[2].x;
                    int rtp = (int)(Screen.height - cn[1].y);
                    int rbt = (int)(Screen.height - cn[0].y);
                    string label = "";
                    Text txt = g as Text;
                    if (txt != null && txt.text != null)
                    {
                        label = txt.text;
                    }
                    else
                    {
                        // TextMeshPro is read through reflection so this assembly never
                        // hard-references Unity.TextMeshPro.dll (which not every game has).
                        string tn = g.GetType().Name;
                        if (tn.IndexOf("TMP", StringComparison.OrdinalIgnoreCase) >= 0
                            || tn.IndexOf("TextMeshPro", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            try
                            {
                                System.Reflection.PropertyInfo pi = g.GetType().GetProperty("text");
                                if (pi != null)
                                {
                                    object v = pi.GetValue(g, null);
                                    if (v != null) label = v.ToString();
                                }
                            }
                            catch { }
                        }
                    }
                    if (label != null)
                    {
                        label = label.Replace("\n", "\\n");
                        if (label.Length > 60) label = label.Substring(0, 60);
                    }
                    Log("UI " + PathOf(g.transform)
                        + " type=" + g.GetType().Name
                        + " rect=[" + rl + "," + rtp + "," + rr + "," + rbt + "]"
                        + " ray=" + (g.raycastTarget ? 1 : 0)
                        + " active=" + g.isActiveAndEnabled
                        + (label.Length > 0 ? " text=\"" + label + "\"" : ""));
                    total++;
                }
                catch { }
            }
        }
        Log("dump done, " + total + " graphics");
    }
}
