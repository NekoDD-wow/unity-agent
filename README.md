# unity-agent

In-process observation and input for **Mono Unity** games, so an agent can look at the
screen and click through the UI **without stealing focus and without moving the real
mouse cursor**.

```
<agent> ──writes cmd.txt──▶ <game process> ──Unity API──▶ UI
                ▲                              │
                └──────── rt.txt / shot.png ───┘
```

No global hooks, no driver, no cursor warping. Everything happens inside the game.

## Why in-process

Because every external approach is dead on arrival for Unity. Measured, not guessed:

| Attempt | Result |
| --- | --- |
| `PostMessage(WM_MOUSEMOVE / WM_LBUTTONDOWN / WM_LBUTTONUP)` to the HWND | call succeeds, game renders an identical frame |
| real `mouse_event` move + click while the window is in the background | before/after screenshot hashes are identical |
| `GetClipCursor` to detect a lock | returns the full screen, no lock visible |
| external `SetCursorPos` | snapped back to the window centre on the next frame |
| real click while the window is foreground | works, but steals focus |

Windows has exactly one system pointer. A virtual HID mouse, `SendInput`, `mouse_event`,
`InjectSyntheticPointerInput` with `PT_MOUSE` — they all drive that same cursor. Touch/pen
injection goes through `WM_POINTER`, which desktop Unity players do not consume.

The full investigation, including what existing tools do and why they do not apply, is in
[`docs/why-in-process.md`](docs/why-in-process.md).

## Install

First put a Doorstop 4 proxy in place. It is the `winhttp.dll` that ships with any
BepInEx 6 **Unity.Mono** build — it is a shim that reads `doorstop_config.ini` and loads
`target_assembly`. Drop it at `vendor\winhttp.dll` or pass `-ProxyPath <file>`. It is
third-party (LGPL-2.1) and is deliberately not vendored here.

```powershell
.\build.ps1 -GameDir 'D:\Games\SomeGame' -Install
```

The script locates `<name>_Data\Managed`, compiles against that game's own Unity
assemblies, and drops:

```
<game>\winhttp.dll                 Doorstop 4 proxy
<game>\doorstop_config.ini         target_assembly = UnityAgent.dll
<game>\.doorstop_version           4.3.0
<game>\UnityAgent.dll              entry point, references no Unity assembly
<game>\UnityAgent.Core.dll         all the work, compiled against this game's Unity
<game>\BepInEx\plugins\UnityAgent\ runtime directory (cmd, log, screenshots)
```

Uninstall: delete those five files and the `BepInEx\plugins\UnityAgent` folder.

**Mono only.** IL2CPP builds have no `Assembly-CSharp.dll` to hook; this tool does not
cover them.

## Commands

Write `BepInEx\plugins\UnityAgent\cmd.txt`, one command per line. It is polled every 4
frames, executed in order, then deleted. Output goes to `rt.txt` in the same folder.

| Command | Effect |
| --- | --- |
| `dump` | Every `Graphic` under every `Canvas`: path, component type, **screen-space rect**, `ray=`, active flag, text (UGUI `Text` and TMP via reflection) |
| `click X Y` | Full UGUI click at client coords: enter → down → up → click, logging the whole raycast stack with component names |
| `down X Y` / `up X Y` | Press or release only |
| `drag X1 Y1 X2 Y2 [steps]` | Multi-frame drag (see below), default 24 steps |
| `scroll X Y AMOUNT` | Wheel at a point; positive scrolls up |
| `btn KEYWORD` | Invoke `onClick` on every enabled Button whose path contains KEYWORD |
| `shot NAME` | In-process screenshot to `NAME.png` |
| `size` | Screen size, fullscreen flag, DPI, frame counter |
| `rects` | Current scene's clickable regions: action name, guide text, hitbox rect |
| `refl TYPE [PATH]` | Reflect every component whose type name contains TYPE, expanding `List<>`, nested objects and `ScriptableObject` assets |
| `cursor` | Print mode, lock state, focus state, captured original |
| `cursor auto` | **Default.** Release the cursor while the window is unfocused, restore the game's own state when it regains focus |
| `cursor free` | Force `CursorLockMode.None` every frame — breaks games that drive a virtual cursor from the locked state |
| `cursor off` | Never touch cursor state |
| `log TEXT` | Write a line to the log |

If you are shipping this inside a game patch (a translation mod, say) rather than using it
as a development harness, default to `cursor off` in the shipped build. Players want the
game's own behaviour; the agent only needs the release while it is working.

`rects` and `refl` are the "read the gameplay" pair. On a visual novel that turned out to be
`GameScene → PointerRectManager → SceneClickRectDatas`, three `ClickRectGroup`s with
`actionName` / `guideText` / `hitboxes[].rect` — the whole interaction surface in one line
of output, without a decompiler.

```powershell
$plug = '<game>\BepInEx\plugins\UnityAgent'
Set-Content -LiteralPath "$plug\cmd.txt" -Value "size`ndump" -Encoding utf8
Get-Content "$plug\rt.txt" -Tail 30
```

Coordinates are **top-left origin, client pixels**, matching `dump` output. `shot` uses
`ScreenCapture` and therefore has no title bar, no border, and is unaffected by occlusion.

## Drag

Drag is the interesting one. `StandaloneInputModule` only promotes a press to a drag after
the pointer moves past `EventSystem.pixelDragThreshold` **on a later frame**. Firing
`pointerDown` → `beginDrag` → `drag` → `endDrag` → `pointerUp` inside a single frame makes
`Slider`, `ScrollRect` and most custom drag handlers do nothing, because they either check
`eventData.dragging` or measure movement across frames.

So `drag` starts a state machine that runs on `Application.onBeforeRender`:

```
frame 0        pointerEnter, pointerDown, resolve dragTarget via GetEventHandler<IDragHandler>
frame 1..N     interpolate position, emit dragHandler once dragging is true
               (beginDrag fires exactly once, when distance >= pixelDragThreshold)
frame N        endDrag, pointerUp, pointerExit
```

Verified on a `Slider`: handle moved `1257,420 → 1100,420`, fill width `143px → 38px`.

## The cursor lock

Unity games often set `Cursor.lockState = CursorLockMode.Locked` at scene start. That is
why the real cursor feels "hijacked": the engine calls `SetCursorPos(window centre)` every
frame. It is invisible to `GetClipCursor` (the clip rectangle stays the full screen), so
cursor-unlock utilities that clear `ClipCursor` do nothing here.

`Cursor.lockState` is managed API — it can only be changed from inside the process.

**Do not just force it to `None`.** That was the first implementation and it broke the game:
many titles carry their own software cursor (a sprite in a `Canvas`) and accumulate raw mouse
deltas into it, treating the last locked position as the origin. Unlock unconditionally and
the two cursors move **in parallel** with a fixed offset that never closes — the game's
cursor trailing the real pointer across the window, then stopping at the window edge while
the real one leaves. Two cursors, moving together, never meeting.

The default is therefore `auto`:

```
frame 45   record whatever lock state the game chose, as its intent
unfocused  Cursor.lockState = None, Cursor.visible = true
focused    Cursor.lockState = <recorded intent>
```

The game behaves exactly as designed while it has focus, and the mouse is yours the moment
you switch away. Verified both directions on the test target: unfocused → `SetCursorPos(400,300)`
lands exactly on `400,300`; refocused → the game's own virtual cursor resumes tracking
(`960,540 → 1392,701` after moving the mouse).

One trap: `Application.isFocused` kept reporting `true` while the window was in the
background. Focus is detected through `GetForegroundWindow()` +
`GetWindowThreadProcessId` matched against the current process id instead.

## Limits

- **Unity 6 needs Doorstop 4.6.0 or newer.** On Unity 6000.3.10f1 the 4.3.0 proxy loads,
  runs `Doorstop.Entrypoint.Start()`, and then the player crashes right after
  `Initialize engine version` — before `Assembly-CSharp` is even reported. Swapping in the
  4.6.0 `winhttp.dll` fixes it with no other change. `build.ps1` writes `4.6.0` to
  `.doorstop_version`; keep `vendor\winhttp.dll` at the same version.
- Mono backend only, UGUI only. Pure IMGUI or custom-drawn games return an empty tree —
  fall back to `shot` plus real input.
- Commands are driven by `Application.onBeforeRender`, which only runs while the game
  renders. `Application.runInBackground` is forced to `true`, but a game that resets it
  will stall the channel when unfocused.
- `shot` is asynchronous: `ScreenCapture.CaptureScreenshot` writes at end of frame.
- A game that reads `Input.mousePosition` directly instead of going through the event
  system will not respond to `click`/`drag`. Nothing outside the engine can fix that
  without a real pointer.
- **Hover-driven hotspots are the common form of that last limit.** One visual novel keeps
  a `PointerRectManager` that recomputes its `matches` list from the real pointer every
  frame, and a click only acts on whatever is already in `matches`. Synthetic events never
  update it, so those regions stay inert however precisely they are clicked. `rects` still
  prints the table, and dialogue/menu buttons still work — the hover layer is the one part
  that needs the real cursor over the target.

## License

MIT. See [LICENSE](LICENSE).
