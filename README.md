# PenLink — iPad as a low-latency pen display for Photoshop

```
 iPad Air (PenLink app)  ──USB-C──  Windows PC (PenLinkHost.exe)
   Apple Pencil: pressure/tilt/hover ─────────►  injected as a real Windows pen (Windows Ink)
   ◄───────── H.264 desktop video (GPU capture → GPU NV12 → hardware encoder)
```

* **Transport:** Apple's own `usbmuxd` tunnel (the same trick Duet/iTunes use). No Wi-Fi, no drivers beyond Apple's.
* **Video:** DXGI Desktop Duplication → D3D11 video processor (scale/letterbox/BGRA→NV12 on the GPU) → hardware
  H.264 MFT in low-latency CBR → TCP (NODELAY) → VideoToolbox async decode → shown immediately (no jitter buffer).
  If the link ever backs up it drops to the next keyframe rather than letting latency build.
* **Pen:** every coalesced Pencil sample is forwarded and injected with `InjectSyntheticPointerInput(PT_PEN)`:
  pressure, tilt, hover. Photoshop reads it through Windows Ink (Preferences ▸ Tools ▸ *Use Windows Ink* — on by default).
* The iPad also draws a local cursor ring instantly, which hides a few ms of round-trip.

## Photoshop-specific behaviour

| Input | What happens on the PC |
|---|---|
| Two-finger drag | Space + left-drag (Hand tool), 1:1 |
| Pinch | Alt + mouse wheel at the pinch centre (Photoshop's default zoom) |
| Two-finger tap / three-finger tap | Undo `Ctrl+Alt+Z` / Redo `Ctrl+Shift+Z` |
| Pencil double-tap | Toggle Brush (`B`) ↔ Eraser (`E`) |
| Pencil Pro squeeze | Alt (eyedropper) for the next stroke |
| Finger touches while the Pencil is down/just lifted | Ignored (palm rejection) |
| Toolbar | Hold keys: Space, Alt, Ctrl, Shift · Tap: Undo, Redo, B, E, `[` `]`, Shift+`[` `]`, X, D, L, V, Ctrl+0, Ctrl+1, Tab, Ctrl+D, Ctrl+T, Ctrl+S |

`--follow-photoshop` streams only the Photoshop window and tracks it as you move/resize it, so the picture fills the iPad.
Shortcuts use US-layout bracket keys.

## Using the iPad without looking at it (iPads without Pencil hover)

iPads before the M2 generation (e.g. Air 5) cannot sense the Pencil above the glass. PenLink works around it with **light-touch aiming**:
resting the tip *lightly* only moves the cursor (a ring follows the tip on the iPad and on the PC monitor, hidden from the stream);
pressing past a threshold starts ink. Tap the **Aim** toolbar button to cycle Off / Light / Med / Firm until it suits your touch.
`--no-overlay` disables the ring on the PC.

## Install

### 1. Windows
1. Install **Apple Devices** (Microsoft Store) or iTunes — it provides the USB service. Plug the iPad in, unlock, tap *Trust*.
2. Download `PenLinkHost.exe` (Actions ▸ *Build Windows host* artifact, or the Release page for tagged versions) and run it (self-contained, nothing else to install). Needs Windows 10 1809+ and a GPU with a hardware H.264 encoder (any NVIDIA/AMD/Intel from the last decade).
3. If Photoshop runs **as administrator**, run PenLinkHost as administrator too (Windows blocks input injection into elevated apps).

### 2. iPad (sideload)
iOS apps can't be built on Windows/Linux, so GitHub builds an unsigned `.ipa` for you:
1. Push this folder to a new GitHub repo (it must be the repo root, so `.github/` and `ios/` are at the top).
2. *Actions ▸ Build unsigned IPA ▸ Run workflow*, then download the `PenLink-unsigned-ipa` artifact.
3. Sideload `PenLink.ipa` with **Sideloadly**, **AltStore** or **SideStore** (they sign it with your Apple ID; free accounts must re-sign every 7 days).

If you have a Mac: `brew install xcodegen && cd ios && xcodegen generate && open PenLink.xcodeproj`, set your team, run.

### 3. Use
Open PenLink on the iPad (it waits), run `PenLinkHost.exe`. It prints the encoder it picked and, every 2 s, fps / bitrate / encode ms / dropped frames. The iPad shows RTT and fps at the top.

## Options (PenLinkHost.exe)

```
--follow-photoshop   --region X,Y,W,H   --monitor N
--fps 60   --bitrate 40 (Mbit/s)   --max-size 2560x1700
--pressure-gamma 0.8 (<1 = lighter touch gives more pressure)
--no-tilt   --flip-tilt-x   --flip-tilt-y
--tcp IPAD_IP[:5005]   (network fallback / debugging)
```

## Honest status — read this

Built and verified here: the Windows host **compiles** (cross-built to a win-x64 exe); the usbmuxd handshake, message framing
and byte-swapped port were exercised against a fake usbmuxd + fake iPad; the Swift wire code and Annex-B parser were run on Linux;
the iPad sources pass a Swift **syntax** check.

**Not verified** (no Windows GPU, iPad or Photoshop was available): screen capture, the hardware encoder
(codec GUIDs were checked against FFmpeg's, but encoder behaviour differs per GPU vendor), pen injection into Photoshop,
and the entire iPad app — it has *not been compiled against the iOS SDK*, so expect to fix a few type errors on the first
`xcodebuild`. Likely first-run tweaks: `--flip-tilt-x/-y` (tilt sign conventions), `--pressure-gamma`, and the encoder
choice on laptops with two GPUs (run Photoshop and the host on the same GPU).

Limits by design: video is H.264 4:2:0 — great for drawing, **not** for judging colour. Latency is ultimately bounded by
capture→encode→decode (expect roughly 25–45 ms end to end, a lot better than Wi-Fi streaming but not a Wacom Cintiq).
Windows only; no audio; one iPad at a time.
