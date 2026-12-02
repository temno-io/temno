# Changelog

What changes for people who use Temno, one section per release. Each version matches the installer
on [temno.io](https://temno.io) and the tag of the same name in this repository.

## 0.1.0.2

- **Direct preview canvas editing.** Double-click any video, image, text or nested clip in the
  Program preview to select it, drag it directly on the canvas, or scale it with 8-point perimeter
  handles, with edge/center snapping (`Alt` bypasses snapping), live Inspector and keyframe updates,
  `Escape` rollback, and single-step `Ctrl+Z` undo.
- **Media library organization and portable offline relink.** Organize footage in nested collapsible
  bins, switch between Grid and List views with S–XL thumbnails, filter by type, status and 8-color
  labels, sort and search by filename or tag, and inspect or reveal timeline usage. Missing assets
  now open a **Relink Offline Media** dialog with folder scanning and sibling auto-matching.
- **Exact NTSC frame rates.** Create or configure projects at 23.976, 29.97 and 59.94 fps with
  accurate playback, audio sync, export pacing, and drop-frame / non-drop-frame timecode.
- **Smaller hardware exports and broadcast-safe audio mastering.** Unified Quality presets
  (`Standard`, `High`, `Maximum`), optional target-bitrate override, and ProRes profiles cut default
  NVENC file sizes by over half at matching quality. Finished exports now limit true peaks to −1 dBTP
  by default and offer whole-program loudness normalization, AAC bitrate, mono/stereo, 44.1/48 kHz
  and 24-bit PCM options.
- **Smooth bounded timeline zoom and unified menus.** Logarithmic zoom slider, continuous
  `Ctrl+wheel`/pinch zoom anchored at the playhead, `Ctrl+=`/`Ctrl+-`/`Ctrl+0` shortcuts, and
  per-timeline saved zoom and scroll positions. Menus, dropdowns and popovers now share one cohesive
  dark style across the editor.
- **Safer, broader MCP agent controls (87 tools).** Adds clip disable (`Shift+E`), atomic batch
  caption edits, clip attribute copy, track locking, media relink, and 10 new agent tools (87 total,
  21 read-only). Agent edits preserve untouched transform fields, keep linked A/V in sync, and scope
  agent `undo` strictly to agent actions. **Settings → MCP** adds **External agent access** modes
  (*Ask in Temno*, *Trusted*, *Read-only*), a live last-request health readout, and streamlined
  client presets (**Claude** default, **Codex**, **Antigravity**, **Grok Build**, **Custom**).
- **Email updates opt-in and non-blocking generation quotes.** Signed-in users can opt in or out of
  Temno release emails from **Settings → Privacy**, and generation credit quotes calculate inline
  without blocking edits.

## 0.1.0.1

- **Signed Windows installer and automatic update checks.** Temno is now distributed as an
  Azure-signed MSIX installer showing **Temno** as the publisher, with no manual certificate setup.
  Installed copies check for updates automatically and, when you choose **Install update**, verify
  the signed package and replace Temno in place while keeping your projects, settings and sign-in.
- **Cloud captions on noisy real-world audio.** Cloud transcription now tolerates noisy and
  overlapping speech without failing alignment or speaker attribution on minor untimed spans, while
  preserving exact word timestamps and overlap counts.
- **Plain cloud transcription error messages.** Desktop clients fail fast on non-transient service
  configuration or balance errors instead of retrying upload slots, and every transcription error
  maps to a plain, user-facing message.

## 0.1.0.0

The first public release of Temno's source and portable `Temno-win-x64.zip` build.
