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

    static void DoClick(float x, float y)
    {
        PointerEventData ped = BuildPointer(x, y);
        if (ped == null) { Log("click: no EventSystem"); return; }
        List<RaycastResult> hits = new List<RaycastResult>();
        EventSystem.current.RaycastAll(ped, hits);
        Log("click " + x + "," + y + " hits=" + hits.Count);
        for (int i = 0; i < hits.Count && i < 5; i++)
        {
            try { Log("  hit[" + i + "] " + PathOf(hits[i].gameObject.transform)); } catch { }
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
                    Vector3 wp = rt.position;
                    string label = "";
                    Text txt = g as Text;
                    if (txt != null && txt.text != null)
                    {
                        label = txt.text.Replace("\n", "\\n");
                        if (label.Length > 40) label = label.Substring(0, 40);
                    }
                    Log("UI " + PathOf(g.transform)
                        + " pos=" + (int)wp.x + "," + (int)(Screen.height - wp.y)
                        + " size=" + (int)rt.rect.width + "x" + (int)rt.rect.height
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
