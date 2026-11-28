# Why this has to run inside the game

A record of what was tried, what failed, and what the measurements actually showed. Written
down because the same dead ends get walked into every time someone builds a "background
computer use" layer for Windows games.

All numbers below come from a Mono Unity 2020.3.25f1 title on Windows 11 (22631, 2560×1440).
The game is a 2D visual novel with a UGUI front end — a friendly target, not a hard one.

---

## 1. The goal

An agent should be able to, while the user keeps working:

- read what the game is showing,
- click buttons and drag sliders,
- **without moving the system cursor, without raising the window, without switching focus.**

The last part is the whole point. Everything else is easy.

---

## 2. Attempt 1 — window messages

The obvious approach. Find the HWND, then:

```
PostMessage(hwnd, WM_MOUSEMOVE,   0, MAKELPARAM(x, y));
PostMessage(hwnd, WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(x, y));
PostMessage(hwnd, WM_LBUTTONUP,   0, MAKELPARAM(x, y));
```

Every call returned success. The game did not change a single pixel.

Before/after captures of the window were byte-identical. Repeating with `SendMessage`
instead (synchronous, waiting for the window procedure) made no difference either.

**Why:** Unity's `StandaloneInputModule` does not read window messages for pointer state. It
polls `Input.mousePosition` (the real cursor position) and `Input.GetMouseButton*` (backed
by the RAW INPUT stack and `GetAsyncKeyState`). `WM_LBUTTONDOWN` is delivered, and then
thrown away because nothing in the engine consumes it.

`PostMessage` works fine for classic Win32 controls and for a lot of WinForms/WPF apps. It
is simply the wrong channel for Unity.

---

## 3. Attempt 2 — real input, but in the background

If the engine reads real input, send real input:

```
SetCursorPos(targetX, targetY);
mouse_event(MOUSEEVENTF_LEFTDOWN, ...);
mouse_event(MOUSEEVENTF_LEFTUP, ...);
```

With the game in the **foreground**, this works — that is how the first screenshots in this
investigation were driven. It also moves the user's cursor, which is what we were trying to
avoid.

So: put the game in the background, activate another window, then send the same events and
compare captures.

```
foreground = other window
before/after capture of the game window: identical
```

Not "slightly different". Identical. An unfocused Unity player **ignores all pointer input**.
It stops processing the input module entirely when it loses focus.

That kills the whole "warp the cursor, click, warp back" family of tricks. Even if you
accept the cursor flicker, the game will not react while it is not the active window.

---

## 4. Side finding — the cursor lock

While measuring, the cursor kept snapping to the centre of the screen. Sampling
`GetCursorPos` every 15 ms for 600 ms gave:

```
1280,731  1280,731  1280,731  ...  1280,731   (40 samples, zero deviation)
```

`SetCursorPos(200, 200)` had no effect: the next sample was already back at the centre.

The intuitive diagnosis is `ClipCursor`. It is wrong:

```
GetClipCursor → L=0 T=0 R=2560 B=1440     (the whole screen)
```

No clip rectangle at all. The cause is Unity's `Cursor.lockState = CursorLockMode.Locked`,
which hides the hardware pointer and calls `SetCursorPos(window centre)` every frame.

Two consequences that matter:

1. **Cursor-unlock utilities cannot help.** Every tool in that category (Mouse Unlocker,
   AutoCursorLock, assorted `ClipCursor` clears) edits the clip rectangle. This lock does not
   use one.
2. **`Cursor.lockState` is managed API.** It lives in `UnityEngine.CoreModule` and can only
   be changed from inside the process. No external program has a channel to it.

The game in question also kept `Cursor.visible = true`, so the user sees a cursor that is
visible, stuck, and impossible to move — which is the "hijacked mouse" experience.

A small detail worth knowing: the game sets the lock **once**, at scene load, not every
frame. A single `Cursor.lockState = None` from inside the process suppresses it for the rest
of the session.

### 4b. The first fix was wrong, and the way it was wrong is instructive

"Set it to `None` and never look back" produced a new bug almost immediately, reported from
a real session: **the game's cursor and the real pointer drifted apart.**

The capture showed two cursors on screen at once. The **large arrow was the game's own
sprite** (`/Canvas - Cursor/VirtualCursor`); the small one was the OS pointer. They did not
fight — they moved **in parallel**, the game's cursor following the mouse with a fixed
offset that never closed. The game's cursor also stopped at the window edge while the real
pointer sailed out freely, and resumed once the pointer came back.

That offset is the tell. The game accumulates raw mouse deltas into its own cursor position,
treating the last locked position as the origin. Under `Locked` that origin is the window
centre, and the real pointer is pinned there too, so the two agree. Force `None` and the real
pointer starts wherever it happens to be while the game keeps accumulating from centre —
same deltas, permanently different origins. Two cursors, moving together, never meeting.

(The tree can also show the sprite off-screen and inactive — `pos=-1500,2580 active=False` —
when sampled after the pointer has left the window. Same offset running away, not a
separate failure.)

The lesson generalised: in a game with a software cursor, `Cursor.lockState` is not just a
visibility flag, it is **the input origin**. Overriding it does not change whether the game
reads input, only where it thinks the pointer started.

### 4c. The policy that actually works

Observe first, then only interfere where it is needed:

```
frame 45   read and remember whatever lock state the game chose  (its intent)
unfocused  Cursor.lockState = None, Cursor.visible = true
focused    Cursor.lockState = <remembered intent>
```

Frame 45 exists because the game sets the state during scene load, and the first few frames
are too early to see it.

Measured on the target:

| State | lockState | SetCursorPos(400,300) | Game's virtual cursor |
| --- | --- | --- | --- |
| foreground | `Locked` | snapped to centre | tracks the mouse (`960,540 → 1392,701`) |
| background | `None` | lands exactly on `400,300` | frozen, disabled by the game |

Which is the behaviour everyone wants: the game is untouched while you play it, and the
mouse is yours the instant you switch away. No global hooks, no driver, no permanent
unlock.

### 4d. `Application.isFocused` is not trustworthy

The first version of the policy used `Application.isFocused`. It reported `true` while
`GetForegroundWindow()` was pointing at a different process entirely — a whole background
session was classified as focused, so the cursor never got released.

The reliable check is Win32:

```csharp
IntPtr h = GetForegroundWindow();
uint pid; GetWindowThreadProcessId(h, out pid);
bool focused = pid == GetCurrentProcessId();
```

Cheap enough to call every frame, and it agrees with what the OS is actually doing.

---

## 5. What existing tools actually do

### cua-driver (trycua/cua, MIT)

The most serious open-source background computer-use driver. On Windows it observes through
**UI Automation** and dispatches input through **window messages to the target HWND**,
defaulting to a background mode that does not raise the window.

It works well on Chromium, Electron, Win32 and UWP apps: a background click on a Chromium
element really does open the menu, with the foreground window unchanged.

For Unity it refuses, correctly, with `escalation: { recommended: "foreground" }` — the
engine has no accessibility tree and ignores window messages, so the only rung left is
"raise the window, then send real input". Which is exactly what we are trying to avoid.

Its "virtual cursor" is an **overlay drawn by the driver**, not a second OS pointer. The real
cursor never moves. That is the right mental model for the whole problem: there is one
pointer, and overlays are cosmetic.

### DualMice

A tool that lets a second **physical** mouse drive a Chrome window while the primary cursor
stays locked in a full-screen game. It distinguishes devices through RAW INPUT and renders a
cursor inside the page through a **Chrome extension**.

Impressive, and not applicable: the virtual cursor exists because a browser extension draws
it. A game has no such surface. It also requires two physical mice.

### Virtual HID drivers

`loki-hidriver` and friends create a software HID mouse device. Windows accepts it as an
input device — and routes it into **the same** single cursor and the same input queue.
There is no per-device cursor on Windows.

### `InjectSyntheticPointerInput`

A real Win32 API (Windows 10 1809+) that injects **touch or pen** contacts at absolute screen
coordinates, without touching the mouse cursor. Promising, with one problem: desktop Unity
players do not process `WM_POINTER`. With `EnableMouseInPointer` off, the system synthesises
mouse messages from the contacts, and those land in the same bucket that `PostMessage` did —
dropped by the input module.

For an app that does consume pointer messages (UWP, pen-aware canvases), this path is worth
keeping in mind.

---

## 6. Why there is no "second mouse" on Windows

Worth stating plainly, because the phrasing "give the agent its own virtual mouse" implies
something the OS does not offer.

Windows maintains **one** system cursor. `SendInput`, `mouse_event`, a virtual HID mouse and
`InjectSyntheticPointerInput` with `PT_MOUSE` all feed that one cursor. Multi-pointer support
exists for **touch and pen** (individual `pointerId`s via `WM_POINTER`) and was briefly
exposed for mice in the now-dead MultiPoint SDK. For a 2020s Windows desktop, one pointer.

So the achievable designs are:

| Design | Real cursor | Works on Unity |
| --- | --- | --- |
| Accessibility tree + semantic invoke | untouched | no tree |
| Window messages | untouched | ignored |
| Real input, background | moved | ignored while unfocused |
| Real input, foreground | moved | works, steals focus |
| Virtual HID mouse | moved (same cursor) | ignored while unfocused |
| Touch/pen injection | untouched | not consumed |
| **In-process synthetic UI events** | **untouched** | **works** |

The last row is the only one that satisfies both constraints at once. It also happens to be
the cheapest.

---

## 7. Conclusion

To drive a Unity game without stealing focus, the code has to run **inside the game**. There
is no external channel, and no third-party tool can manufacture one.

Once you accept that, the rest is normal engine work: build a `PointerEventData`, raycast
`EventSystem.current`, dispatch `ExecuteEvents` handlers. No hooks, no Harmony, no IL
patching.

---

## 8. Getting in, on a bad runtime

The target runtime turned out to be hostile to the usual loaders:

```
Mono mscorlib 4.0.30319.17020 (.NET Standard 2.0 profile)
Supports SRE: False
```

`Supports SRE: False` means **Reflection.Emit is unavailable**. Every Harmony-based loader
dies at startup with `HarmonyException: IL Compile Error`, because Harmony compiles its
patches at runtime. BepInEx 5.4.x, 5.4.23.x and 6.0.0-pre all fail this way, as does the
Cecil-based workaround once it moves past the first patch.

What does work: **Doorstop 4**, which loads a plain assembly into the process and calls a
known entry point. No patching, no codegen.

Two more traps appeared, both worth recording:

**Trap 1 — a 424 storm.** Loading an assembly that references `UnityEngine` while
`Assembly-CSharp` is still being deserialised breaks Unity's script mapping: hundreds of
`referenced script ... is missing!` errors. The fix is a two-stage load:

- `UnityAgent.dll` — the Doorstop entry. References **nothing** from Unity.
- It waits for the `AssemblyLoad` event naming `Assembly-CSharp`.
- Only then does it `Assembly.Load(File.ReadAllBytes("UnityAgent.Core.dll"))` and invoke
  `Init` **through reflection**.

**Trap 2 — `AddComponent` also breaks it.** Adding a custom `MonoBehaviour` is the natural
way to get a per-frame tick, and it reproduces the 424 storm even with the two-stage load.
`Application.onBeforeRender += Tick` gives a per-frame callback with no component at all,
and stays clean.

So the final shape is: Doorstop entry → reflection into a Unity-aware core assembly →
`onBeforeRender` → read `cmd.txt`, dispatch, write `rt.txt`. Nothing is patched; nothing is
generated at runtime; nothing needs SRE.

---

## 9. Synthesising the events

### Click

```csharp
var ped = new PointerEventData(EventSystem.current);
ped.position = new Vector2(x, Screen.height - y);   // caller uses top-left origin
ped.pressPosition = ped.position;
ped.button = PointerEventData.InputButton.Left;

EventSystem.current.RaycastAll(ped, hits);
ExecuteEvents.Execute(hits[0].gameObject, ped, ExecuteEvents.pointerEnterHandler);
ExecuteEvents.Execute(hits[0].gameObject, ped, ExecuteEvents.pointerDownHandler);
ExecuteEvents.Execute(hits[0].gameObject, ped, ExecuteEvents.pointerUpHandler);
ExecuteEvents.Execute(hits[0].gameObject, ped, ExecuteEvents.pointerClickHandler);
```

Works on `Button`, `Toggle`, `Dropdown`, and anything that implements the pointer interfaces.

One observation: `Button.onClick.Invoke()` is **not** equivalent to a real click. A settings
button that opened its panel on a synthetic click did nothing when its `onClick` was invoked
directly. The game had additional `pointerDown` handling. Always go through the pointer
handlers when the goal is "behave like a user".

### Drag — this is the part that needs frames

The naive version (down, beginDrag, a few drags, endDrag, up — all in one frame) does
nothing. `StandaloneInputModule` only promotes a press to a drag after the pointer has moved
past `EventSystem.pixelDragThreshold` **on a subsequent frame**. `Slider`, `ScrollRect` and
most custom handlers key off `eventData.dragging` or off movement measured across frames.

So drag is a **state machine driven by the frame callback**:

```
step 0        pointerEnter, pointerDown
              dragTarget = ExecuteEvents.GetEventHandler<IDragHandler>(pressTarget)
step 1..N     interpolate the position along the path, set ped.delta, advance
              on the first step where distance >= pixelDragThreshold:
                  ped.dragging = true
                  beginDragHandler    (exactly once)
              every step after that:
                  dragHandler
step N        endDragHandler, pointerUp, pointerExit
```

24 steps at 60 fps is ~400 ms, which is slow enough to look like a drag and fast enough not
to be noticeable.

Verified on a `Slider`:

```
drag start 1257,420 -> 1100,420 steps=24 press=Handle dragTarget=Slider threshold=10
drag begin at step 2
drag done began=True

handle: 1257,420  ->  1100,420
fill:   143px     ->  38px
```

### Scroll

`ped.scrollDelta = new Vector2(0, amount)`, resolve with
`GetEventHandler<IScrollHandler>`, dispatch `scrollHandler`. Positive scrolls up.

### Screenshot

`ScreenCapture.CaptureScreenshot(path)` inside the process gives the pure client area at the
real render resolution — no title bar, no border, no window capture, unaffected by occlusion.
Asynchronous: the file appears at end of frame.

---

## 10. What this costs

Honest accounting:

- **Mono only.** IL2CPP games have no `Assembly-CSharp.dll`; the Doorstop entry has nothing
  to hook. Those need the BepInEx 6 IL2CPP stack instead.
- **UGUI only.** A tree of `Canvas`/`Graphic`/`Selectable` is what makes `dump`, `click` and
  `drag` meaningful. Pure IMGUI or custom-drawn games return an empty tree; only `shot`
  survives, and input falls back to real events.
- **Frame-driven.** Commands ride `onBeforeRender`, which only fires while the game renders.
  `Application.runInBackground` is forced on, but a title that turns it back off will stall
  the channel when unfocused.
- **Not a security boundary.** `cmd.txt` is filesystem access inside the game directory.
  Anything that can write it can drive the game. That is acceptable for a local
  single-user tool and should be revisited if this ever runs somewhere shared.

The compensating benefit is that none of the OS-level machinery is touched: no global hooks,
no drivers, no cursor warping, no window reordering, no focus changes. The user's session is
untouched, which was the entire requirement.
