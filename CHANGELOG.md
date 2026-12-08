# Changelog

What changes for people who use Temno, one section per release. Each version matches the installer
on [temno.io](https://temno.io) and the tag of the same name in this repository.

## 0.1.0.4

- **Caption box styles, sliding Highlight Block, and live Inspector preview.** Captions and text
  overlays now center backgrounds and Highlight Blocks on real glyph ink, render Gaussian-blurred
  drop shadows and round-join vector outlines with configurable width, and add `Solid`, `Gradient`,
  `Glass`, `Glow`, and `Underline` box styles with `Roundness` and `Padding` controls. **Highlight
  Block** adds smooth `Slide` motion with concentric rounding, neighbor-word gap clamping, and a
  per-letter active-word color wipe (`Auto contrast`, `Base`, or `Custom`). The `ColorWell` picker
  now uses a saturation-by-brightness box with a hue slider, Inspector clip headers and tabs stay
  pinned while scrolling, numeric and color fields preview live while typing or scrubbing (`Escape`
  reverts cleanly), and **Index → Transcript** fixes word spacing, linked A/V deduplication, range
  selection, and one-click `Clear`.
- **Local captions stay aligned after Remove Silence.** Local Whisper captions and the transcript
  Index now time recognized words directly against the audio, so words beside a removed pause stay
  anchored to the remaining speech. Temno refreshes older cached timings automatically when
  transcription is requested.
- **Moment detection and calmer timeline markers (94 MCP tools).** Detect visual shot cuts and
  fades, per-track audio loudness and excitement peaks, and visually similar frames from a
  reference frame or image (powered by a bundled Apache-2.0 SigLIP 2 vision model with
  perceptual-hash prefiltering) from the Media Library, **Edit → Detect Moments**, or MCP
  (`detect_shot_cuts`, `detect_audio_moments`, `find_similar_frames`). **Index → Markers** adds a
  non-wrapping segmented kind filter, cleaner scored cards, and Clear-by-kind, while the timeline
  ruler stacks calm sky, amber, and orchid marker heads and duration bars clear of the playhead.
- **Home project manager with multi-select, Recycle Bin delete, and disk sizes.** Manage projects
  directly from Home with **Select** mode (`Ctrl+Click`, `Shift+Click`, `Ctrl+A`, `Delete`, `F2`,
  `Esc`), a **Grid / List** view toggle, background package disk-size calculation and **Sort by
  Size**, lock-free **Rename** and **Duplicate**, safe **Delete project…** to the Windows Recycle
  Bin (separate from **Remove from list**), one-click **Clean up missing**, and automatic discovery
  of unlisted `.temno` and `.palmier` packages on disk.
- **Reference images in chat, streaming own-key chat, and lighter hosted turns.** Attach up to four
  PNG or JPEG reference images to a chat message via the image button, paste, or dragging anywhere
  onto the Chat panel, on both hosted and own-key chat. Hosted turns now load tool groups on demand
  for smaller prompt holds and faster first responses. Own-key chat adds live streaming replies,
  model and effort pickers, Anthropic prompt caching, and OpenAI-compatible endpoints (such as
  OpenRouter).
- **Expanded hosted model roster and provider brand icons.** Hosted chat expands to **18 models**
  with **Claude Fable 5.2**, **Claude Opus 4.6**, **GPT-6.2 Astra**, **GLM-5.4**, and **Muse
  Ember**, and model pickers across Hosted Chat, **Settings → AI Chat**, and the **Generate** panel
  (Image, Video, Audio, Upscale) now display crisp native brand marks beside each creator and model
  family.
- **Complete MCP tool annotations and parameter docs.** All **94 MCP tools** (22 read-only) now
  publish full MCP titles and annotations (`readOnlyHint`, `destructiveHint`, `idempotentHint`,
  `openWorldHint`), complete parameter documentation, and clearer tool guidance, alongside fixes
  for transparent high-DPI caption preview overlays and Media Library List-view folder moves.

## 0.1.0.3

- **Native Lottie animation playback and crisp export.** Import `.json` and `.lottie` animations and
  play them natively via ThorVG 1.1.0 across Media Library thumbnails, timeline filmstrips, Source
  monitor, Program preview, and video export. Animations render directly at clip output resolution
  so scaled lower thirds stay sharp, time accurately to project seconds across 24/30/60 fps
  timelines with trim, speed, and hold-last-frame, show size, frame rate, length, missing-font
  warnings, and template slots in the Inspector, and sample frames in MCP `inspect_media`.
- **Real-time GPU color grading playback.** All 11 color adjustments (`Exposure`, `Contrast`,
  `Saturation`, `Temperature & Tint`, `Highlights & Shadows`, `Levels`, `Vibrance`, `Color Wheels`,
  `Curves`, `Hue Curves`, and 3D `.cube` `LUT`) now execute in a single Direct3D 11 compute pass
  with cached GPU buffers and pooled preview frames, holding full-frame-rate preview playback even
  with every color adjustment stacked simultaneously.
- **Timeline In/Out marks, range export, and still frame export.** Set optional per-timeline In and
  Out marks (`I`, `O`, `X`, `Shift+X`, `Shift+I`/`Shift+O`, or draggable `[` / `]` ruler handles),
  export exact `[In, Out)` ranges (including smart-render stream copies and synced audio), and
  export color-matched PNG or JPEG still frames via **File → Export Frame…** (`Ctrl+Shift+E`) at
  timeline size, `1280×720` Thumbnail, or custom dimensions.
- **Audio crossfades, J-cut / L-cut split trims, and agent audio metering (91 MCP tools).** Add
  constant-power or equal-gain crossfades between adjacent audio clips with Inspector controls and
  identical preview/export mixing. Expands the MCP surface to **91 tools** (22 read-only), adding
  `inspect_audio` (BS.1770-4 LUFS, true peak, clipping, silence spans, and dialogue-to-bed ratio),
  `split_av_trim` (independent linked A/V J-cut and L-cut trims), `set_timeline_marks`, and
  consent-gated `export_frame`.
- **Direct preview rotation.** Hover just outside any corner of an armed 8-point preview overlay
  (or hold `Ctrl` on a corner handle) to rotate video, image, text, and nested clips directly on
  the canvas with magnetic cardinal snapping, `Shift` 15° snapping, `Alt` snap bypass, pivot
  crosshair and live degree readout, live Inspector/keyframe sync, `Escape` rollback, and
  single-step `Ctrl+Z` undo.
- **Animated generating media states and live update progress.** Generating AI assets and queued
  imports now display a live shimmer overlay with phase labels, monotonic progress, reduced-motion
  support, and blurred reference backdrops across the Media Library, Preview, and Timeline (fixing
  actively rendering hosted jobs from appearing Offline). In-app MSIX updates now show a live
  stage-by-stage progress bar (download, verify, install) and reopen Temno automatically once
  installation finishes.
- **Consistent Undo/Redo for open Inspector edits.** Toolbar and Edit-menu Undo/Redo now commit open
  Inspector field edits before undoing, matching `Ctrl+Z`/`Ctrl+Y`.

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
