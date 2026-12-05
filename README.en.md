[中文](README.md) | [Changelog](CHANGELOG.md)

# BDTool — Blu-ray Disc Editor

A command-line tool for adding or removing subtitle and audio tracks on Blu-ray
discs (BDMV), rebuilding the index files, and packaging the result into a
playable ISO. It supports single-segment discs, seamless-branching discs, and 3D
discs (SSIF/MVC), plus version checks and online self-update.

- Main program: `BDTool.exe` (repository root, after deployment)
- Source: `src/` (.NET, WPF)
- Build: `cd src; dotnet build -c Release --nologo`
- Deploy: `Copy-Item src\bin\Release\net10.0-windows\* . -Recurse -Force`

> The GUI starts only when no arguments are given; with any argument the program
> runs a command, or prints an error and exits.
>
> Exit codes: 0 = success; 1 = `--check-update` found a newer version; 2 = unknown
> command / missing arguments / preflight abort; 3 = update check or download failed
> (rate limited / network unreachable / repository or asset missing / invalid package);
> 4 = update target not writable / not enough disk space;
> 5 = wait for process timed out / replacement failed (rolled back).
>
> Every run with arguments writes `run_<timestamp>.log` next to the executable
> (capped at 4 MB). Report files and engine logs are in Chinese; `--help` and
> `--version` can be switched to English with `--lang en` (see §9).

---

## 1. Commands at a glance

| Command | Purpose |
|---|---|
| `--help` | Categorized command reference; exit code 0 |
| `--version` | Program version, build time, runtime |
| `--selftest <report>` | Core algorithm self-test: EpScan / MPLS STN / PlayListMark chapters / CLPI ProgramInfo / InjectGuard / timeline / sync bytes / TrueHD / TrueHD+AC-3 companion pair / **post-injection TrueHD verification loop (major sync CRC / parameter consistency / per-AU bytes / ffprobe)** / SUP timeline shift / PGS boundary rules / PGS HDR palette / online-update pure logic / silent AC-3 synthesis / track extraction (group AC: PGS/AC-3/DTS-HD/TrueHD/LPCM/video + time range) / SSIF re-interleave / structural fixes (MPLS 2.1 STN_table_SS sync & refusal, secondary-reference renumbering, index·MovieObject·BDJO) / **lossless MPLS trim (group V: in/out & duration, IRAP snapping, mark drop/shift, branching across PlayItems, out-of-range, multi-angle, SubPath/extension guards)** (synthetic data + read-only copy of a real disc, takes seconds; exit code 2 on failure) |
| `--dump <job file>` | Scan the disc structure and list every playlist with its streams (job file: two lines — BDMV path, report path) |
| `--diag <BDMV> <report>` | Disc-type diagnosis: single-segment / seamless-branching / 3D, with playlist details and clip-reuse statistics |
| `--verify <BDMV> <report>` | Integrity check: actual packet count per clip vs. the count declared in CLPI; detects truncation or replacement |
| `--compare <source BDMV> <output BDMV> <report>` | Compare a build against the source: file differences, added/removed streams, attribute changes |
| `--epscan <m2ts> <clpi> <report> [video PID]` | EP_map scan cross-check (H.264 / HEVC / MPEG-2 / VC-1): per-entry SPN comparison, PTS judged against the 512-tick quantization window, entry-set differences (EP_map only lists entry points) and a 10-row sample table; **the video PID is auto-detected from the CLPI ProgramInfo/CPI** (no hard-coded 0x1011) and can be overridden by the 5th argument (hex), with a clear error (exit 2) when it cannot be determined; see `docs/epmap-accuracy.md` |
| `--ssifcheck <ssif> <base m2ts> <report> [original SSIF]` | SSIF 3D interleave structure check: packet-level base-path comparison (188 bytes) plus ATS-timeline verdict, and checks that base/dependent extents alternate and stay within block limits; when the original SSIF is given, the dependent view is additionally compared packet by packet (192 bytes, ATS included). See `docs/ssif-validation.md` and `docs/ssif-reinterleave.md` |
| `--ssifrebuild <new base m2ts> <original SSIF> <output SSIF> <report> [reference SSIF]` | SSIF re-interleave: rebuild the 3D interleave from the injected base m2ts plus the original dependent view, reusing the original 6144-byte block layout (this is the `--inject3d` 3D path). With a reference SSIF it byte-compares the result (re-interleaving an unmodified disc reproduces the original SSIF exactly) |
| `--dtsinfo <file> <report>` | DTS / DTS-HD parsing self-check (frame count, channels, sample rate, duration) |
| `--thdinfo <file> <report>` | TrueHD / MLP parsing self-check (frames, sample rate, channels, duration); **every** major sync is validated with its 16-bit checksum, and sample rate / channels / bit depth / samples-per-AU are checked for consistency across the whole stream (divergences are listed) |
| `--thdverify <m2ts> <PID hex> <report> [source THD]` | **Post-injection TrueHD verification loop**: demux the PID's TrueHD stream from the m2ts and check it frame by frame — PES structure (`00 00 01 FD` / `0F 81 72` / PTS step 75), the 16-bit checksum of every major sync, whole-stream parameter consistency, **per-AU byte comparison (count + contents)** against the source THD when given, and ffprobe identification. The report lists PES/AU/major-sync counts, CRC failures, parameters, PTS range/step, ffprobe result and the verdict. Exit code 0 = PASS / 1 = FAIL / 2 = bad arguments or runtime error. `--apply2` runs the same check automatically after injecting a TrueHD track (warnings only, never aborts) |
| `--mkac3 <input THD> <output AC3> <bitrate kbps> <report>` | Create the AC-3 companion track for a TrueHD stream (ffmpeg decode + encode); the report lists source/output duration, frames, channels, bitrate and size. If only a compatibility placeholder is needed, use `--mkac3silent` — **no ffmpeg required** |
| `--mkac3silent <output AC3> <duration ms> <bitrate kbps> <channels> <report>` | Synthesize a **silent AC-3 companion track** directly (no ffmpeg): correct frame-header CRCs, 1/2/6 channels, 32–640 kbps; pure silence, for compatibility placeholder use only (see `docs/silent-ac3.md`) |
| `--sup <job file>` | SUP subtitle file information (job file: two lines — SUP path, report path) |
| `--sup-shift <input SUP> <output SUP> <offset ms> <report>` | Shift the whole SUP (PGS) timeline: move each display set's PTS/DTS as a unit (negative = earlier); display sets that end up at/before time 0 are dropped as a whole (PCS and ODS together), then segment bytes and monotonicity are self-checked |
| `--sup-hdr <input SUP> <output SUP> <report> [--ref-white 203] [--peak 1000] [--bt709]` | Convert an SDR subtitle palette to a UHD/HDR **BT.2020 + PQ** palette: only the Y/Cr/Cb bytes of PDS segments change (alpha, segment structure, PTS and ODS stay identical), followed by a byte-level structural self-check; defaults are a 203-nit reference white and a 1000-nit peak, `--bt709` keeps the BT.709 matrix and only applies PQ |
| `--extract <BDMV> <mpls> <PID hex> <output file> <report>` | **Track extraction**: extract one track by playlist into a standard file (PGS→`.sup`, AC-3→`.ac3`, E-AC-3→`.eac3`, DTS/DTS-HD→`.dtshd`, TrueHD→`.thd`, LPCM→`.wav`, H.264→`.h264`, HEVC→`.hevc`); cropped to each PI's in/out with PTS mapped onto the playlist timeline; the kind is auto-detected from STN/PMT and the result is re-read with the project's parsers as a self-check (exit 0 = success) |
| `--extract-pid <m2ts> <PID hex> <output file> <report>` | Extract a whole track directly from one m2ts (kind auto-detected: PMT first, then PES payload sniffing; IG menus / text subtitles / MPEG-2 / VC-1 are not supported) |
| `--extract-all <BDMV> <mpls> <output dir> <report>` | Extract every track of the playlist into the output directory as `<mpls>_<pid>_<language>.<ext>`; each clip is scanned once (all tracks demuxed in one pass), unsupported streams are listed and skipped |
| `--pidscan <m2ts> <report>` | PID packet-count statistics |
| `--refs <BDMV> <report>` | Reference check: index titles → movie objects / BDJO → playlists (BD-J aware; PlayPL immediates and GPR data flow are resolved, runtime-only targets are labelled dynamic) |
| `--mplsx <mpls> <report>` | Dump the MPLS ExtensionData: 2.1 STN_table_SS (per-PlayItem PG/IG entries and 3D flags), 2.2 SubPath (type 8/9 and clip), 3.5 UHD static metadata (HDR type / maxCLL / maxFALL); reports "no ExtensionData" when absent |
| `--apply2 <job file>` | **Core**: single-segment injection (subtitle / audio / track removal + CLPI/MPLS rebuild) |
| `--inject3d <job file> <report>` | **3D one-shot dual path**: the 2D path injects into the m2ts as before; the 3D path no longer splices into the SSIF in place — it **re-interleaves** the SSIF from the injected base m2ts plus the original dependent view using the original 6144-byte block layout (base view matches the m2ts packet for packet, dependent view is preserved as-is), then updates the 2D/3D playlists and CLPI |
| `--iso <job file>` | ISO packaging (UDF 2.50 + automatic CERTIFICATE padding) |
| `--guibuild <job file>` | Batch build using the GUI workflow |

Version updates:

| Command | Purpose |
|---|---|
| `--check-update [--force]` | Check the latest GitHub Release: the GitHub API has a 5 s timeout per request and falls back to `releases.atom` (not rate limited) when the API fails; results younger than 6 h are reused from the cache without any request, `--force` refreshes. Prints current version / data source / latest version / asset / whether an update exists. Exit 0 = up to date, 1 = update available, 3 = check failed (rate limited / network unreachable / repository or asset missing) |
| `--update [--yes]` | Check, download and install (foreground progress; the check also prefers the 6 h cache): after download+verification it starts the updater copied to `%TEMP%`, exits, and the updater replaces the files and launches the new version; `--yes` skips confirmation |
| `--apply-update <zip> <target dir> [--wait-pid N]` | Internal updater mode: wait for the pid (up to 60 s) → extract to a temp subdirectory → back up old files → replace → launch; rolls back on failure and writes `<target dir>\update.log` |

Seamless-branching specific:

| Command | Purpose |
|---|---|
| `--plan <mpls> <sup> <report>` | Segmentation plan: where subtitles fall on the playlist timeline and how that maps to clip-local time in each clip |
| `--split <mpls> <sup> <output dir> <report>` | Split subtitles per clip — one SUP per clip |
| `--injectclips <BDMV> <mpls> <sup> <output dir> <PID> <report> [count] [clip filter]` | Inject clip by clip |
| `--finish <BDMV> <mpls name> <comma-separated clips> <PID> <report>` | Rebuild each clip's CLPI and append the stream to every PI |
| `--mplsall <BDMV> <comma-separated clips> <PID> <report>` | Disc-wide consistency: append the stream to every playlist that references only this set of clips |

Playlist marks (PlayListMark):

| Command | Purpose |
|---|---|
| `--marks <mpls> <report>` | List the playlist's chapter / link marks (type, PlayItem, playlist-timeline time, duration; the report ends with a ready-to-reuse job-file block) |
| `--marks-set <mpls> <job file> <output mpls> <report>` | Rewrite the PlayListMark section from a job file: playlist time is mapped to `(PlayItem, in-PI time)`, only that section and the header addresses change, then the result is self-checked |
| `--autochapters <m2ts> <clpi dir> <output job file> <report> [options]` | **Auto chapters (detect only, disc untouched)**: ffmpeg blackdetect / silencedetect (optional scene) → candidate chapter points, snapped to CLPI EP_map entry points, de-duplicated and merged by minimum gap; prints a preview table (time / source / snap loss) and a `--marks-set`-compatible job file; with `--mpls <mpls>` the times map onto the real playlist timeline |
| `--autochapters-apply <mpls> <m2ts> <clpi dir> <report> [options]` | Auto chapters written **directly** into the MPLS: backs up `<mpls>.bak` first, changes only the PlayListMark section, then re-reads it like `--marks` and verifies every time entry (nothing is produced on failure) |

MPLS-level lossless trimming (head / tail):

| Command | Purpose |
|---|---|
| `--trim <mpls> <clpi dir> <output mpls> <head ms> <tail ms> <report>` | Change only PlayItem `in_time`/`out_time` and PlayListMark — **no re-encode, CLPI/M2TS untouched** (video/audio/subtitles/3D are trimmed together; menus and multi-track are preserved); the in-point snaps to an EP_map IRAP, seamless-branching discs are mapped on the playlist timeline, multi-angle discs are refused, and the result is re-read and verified (0 = no trim) |

---

## 2. Typical workflows

### 2.1 Single-segment disc (most common)

```
# 1) Inspect the disc
BDTool.exe --diag "X:\disc\BDMV" diag.txt

# 2) Prepare the injection (copy the source disc into a build directory first)
#    job.txt:
#      SRC_M2TS=X:\disc\BDMV\STREAM\00001.m2ts
#      DST_M2TS=Y:\build\BDMV\STREAM\00001.m2ts
#      SRC_MPLS=X:\disc\BDMV\PLAYLIST\00001.mpls
#      DST_MPLS=Y:\build\BDMV\PLAYLIST\00001.mpls
#      SRC_CLPI=X:\disc\BDMV\CLIPINF\00001.clpi
#      DST_CLPI=Y:\build\BDMV\CLIPINF\00001.clpi
#      PI=0
#      SUB=12A2|zho|0|C:\subs\zh.sup
#      AUD=1102|zho|0|C:\audio\zh.ac3
BDTool.exe --apply2 job.txt

# 3) Package the ISO
#    iso.txt: build directory, ISO path, volume label, log path
BDTool.exe --iso iso.txt

# 4) Compare the result
BDTool.exe --compare "X:\disc\BDMV" "Y:\build\BDMV" cmp.txt
```

### 2.2 Seamless-branching disc (the feature is split into segments)

```
BDTool.exe --diag   "X:\disc\BDMV" diag.txt
BDTool.exe --plan   "X:\disc\BDMV\PLAYLIST\00001.mpls" "C:\subs\zh.sup" plan.txt
BDTool.exe --split  "X:\disc\BDMV\PLAYLIST\00001.mpls" "C:\subs\zh.sup" Y:\split rep.txt
BDTool.exe --injectclips "X:\disc\BDMV" "X:\disc\BDMV\PLAYLIST\00001.mpls" "C:\subs\zh.sup" Y:\out 12A2 inj.txt
BDTool.exe --finish "Y:\build\BDMV" 00001.mpls "00501,00503,00506" 12A2 fin.txt
BDTool.exe --iso    iso.txt
```

Key points:

- Subtitles are split along the playlist timeline, but are written into each
  clip using **absolute PTS inside that clip**, so the injection base must be 0
  when injecting (`--injectclips` already does this internally).
- A clip referenced by several PIs is injected only once.
- Playlists that reference clips which were not injected are skipped by
  `--mplsall`, and the report explains why.

### 2.3 3D disc (SSIF/MVC) — one-shot dual-path injection is recommended

```
# 1) Confirm the disc type and that SSIF is complete
BDTool.exe --diag   "X:\disc\BDMV" diag.txt
BDTool.exe --verify "X:\disc\BDMV" ver.txt

# 2) One-shot dual-path injection
#    (source disc is read-only; output goes to the working directory; same-named files are overwritten)
#    inject3d.txt:
#      SRC_BDMV=X:\disc\BDMV
#      DST_BDMV=Y:\build\BDMV
#      MPLS=00001.mpls
#      PID=1207
#      SUB=1207|zho|0|C:\subs\zh.sup
#      AUD=1103|zho|0|C:\audio\zh.dtshd
BDTool.exe --inject3d inject3d.txt report.txt

# 3) Validate / package
BDTool.exe --verify "Y:\build\BDMV" ver2.txt
BDTool.exe --iso    iso.txt
```

What the one-shot dual path does:

- It decides from the file system whether the clip has a
  `STREAM\SSIF\<clip>.ssif`: if yes, both the 2D and the 3D path run; if not,
  only the m2ts is injected.
- **2D path**: injects into the base m2ts with the splicer as before (single ATS
  timeline).
- **3D path**: no longer splices into the SSIF in place (an SSIF is "two views,
  each with its own ATS timeline, alternating 6144-byte blocks"; in-place splicing
  rewrites the base-view ATS into a fake +1 sequence and puts subtitle packets
  into dependent blocks — see `docs/ssif-validation.md`). Instead it re-interleaves
  the SSIF from **the injected base m2ts + the original dependent view**, reusing
  the original block layout: base packets keep the new m2ts's bytes and ATS,
  dependent packets keep the original SSIF's bytes and ATS, nothing is re-timed;
  new subtitle packets can only land in base blocks (`docs/ssif-reinterleave.md`).
- Both paths use **the same new PID and the same base PTS**, so subtitle and
  audio timelines stay aligned. Output is written into `DST_BDMV`. After injection
  the CLPI EP_map is rebuilt, and the track is appended to every playlist that
  references only this clip (one for the 3D SubPath playlist and one for the 2D
  playlist).
- After writing the 3D path, the full `--ssifcheck` logic runs automatically on the
  output (packet-level base view + ATS timeline + interleave block alternation) and
  the conclusion goes into the report; run
  `--ssifcheck <ssif> <m2ts> <report> <original SSIF>` manually when you also want
  the dependent view compared packet by packet.
- A line-by-line log (`[双路] 2D 路径完成 …` / `[双路] 3D 路径完成 …`) and the
  self-check conclusion are written into the report.

The GUI offers the same capability: after opening a BDMV, the status bar shows
`盘类型：3D 盘（检测到 SSIF）` ("disc type: 3D disc, SSIF detected") and the
toolbar shows a `3D 双路注入` checkbox; with it checked, `开始构建` ("start
build") performs the dual-path injection.

> The older manual two-pass `--apply2` flow is no longer recommended: an SSIF is
> not a single-timeline stream, and applying `--apply2` directly to a `.ssif`
> breaks the 3D interleave. To drive the 3D path explicitly, use
> `--ssifrebuild` (inject the m2ts first, then re-interleave from the new m2ts
> plus the original SSIF).

Measured result: for an unmodified disc, re-interleaving from the original m2ts
plus the original SSIF reproduces the original SSIF **byte for byte**
(28,529,915,904 bytes, identical SHA256) — the extract / repack logic faithfully
rebuilds the "two source streams interleaved in 6144-byte blocks" structure.

### 2.4 TrueHD + AC-3 companion track (AUDPAIR)

Retail Blu-ray TrueHD tracks often carry a TrueHD stream plus an AC-3 companion on
the **same PID** (PMT: a single `stream_type 0x83`; PES substream tags `0F 81 72`
= TrueHD and `0F 81 76` = AC-3). BDTool can reproduce that layout:

```
# 1) Create the AC-3 companion (choose one)
#    a) With ffmpeg: decode the TrueHD and re-encode real content
#       (requires ffmpeg on PATH, e.g. C:\ffmpeg\bin)
BDTool.exe --mkac3 "X:\audio\jpn.thd" "C:\audio\jpn_640k.ac3" 640 mkac3.txt
#    b) Compatibility placeholder only: synthesize a silent AC-3 directly,
#       no ffmpeg required (recommended; see docs/silent-ac3.md)
#       --mkac3silent <output AC3> <duration ms> <bitrate kbps> <channels> <report>
BDTool.exe --mkac3silent "C:\audio\jpn_640k.ac3" 5400000 640 6 silent.txt

# 2) Interleave both streams into one new PID with AUDPAIR
#      AUDPAIR=<PID>|<language>|<delay_ms>|<TrueHD path>|<AC3 path>
BDTool.exe --apply2 job.txt
```

- **Silent companion (`--mkac3silent`)**: the companion track only exists for
  compatibility with older players, so its content does not have to match the feature.
  Repeating one CRC-correct silent AC-3 frame is enough (at 48 kHz one frame is 1536
  samples = 32 ms, frame bytes = bitrate/250 kilobytes): zero processes, zero encoding
  loss. `--mkac3` instead decodes + encodes with ffmpeg, keeps the companion's real
  content, but depends on ffmpeg and is lossy. Frame structure, CRC algorithm and
  measurements are documented in **`docs/silent-ac3.md`**.
- One PES per TrueHD frame (PTS step 75 ticks = 40 samples) and one PES per AC-3
  frame (PTS step 2880 ticks = 1536 samples = 32 ms); the two PES streams are
  interleaved into the same PID in PTS order.
- The PMT has exactly one 0x83 entry with 11 bytes of ES_info (`05 04 "AC-3"` plus
  the Dolby private descriptor; last byte 0x05 for stereo / 0x0F for multichannel).
  MPLS/CLPI still register one TrueHD audio track (coding 0x83, fmt 0x31 stereo /
  0x61 multichannel), and players expose both substreams from the same PID.
- Synthetic-data self-test coverage: `--selftest` group H. `AUDPAIR` coexists with
  the existing `AUD=` and does not affect it.

### 2.5 Playlist marks (chapters)

Chapter jump points of a Blu-ray playlist live in the MPLS PlayListMark section
(`mark_type=1` chapter / `0` link point). BDTool can list and rewrite that
section while leaving every other byte untouched:

```
# 1) List the marks (time = playlist timeline; the report ends with a ready-to-copy
#    job-file block that uses 90 kHz ticks to keep full precision)
BDTool.exe --marks "X:\disc\BDMV\PLAYLIST\00001.mpls" marks.txt

# 2) Edit the job file, then rewrite (one mark per line: type|playitem|time|pid|duration;
#    lines starting with # are comments)
#      1|0|00:00:00.000|FFFF|0
#      1||00:10:00.000||          ← empty playitem = derive the PI from playlist time
BDTool.exe --marks-set "X:\disc\BDMV\PLAYLIST\00001.mpls" job.txt "Y:\build\BDMV\PLAYLIST\00001.mpls" set.txt

# 3) Read it back
BDTool.exe --marks "Y:\build\BDMV\PLAYLIST\00001.mpls" check.txt
```

- Job-file time is always **playlist-timeline** time (`HH:MM:SS.mmm` or 90 kHz ticks);
  when writing, `PlaylistTimeline` maps it to `(PlayItem index, in-PI time) → mark_time_stamp (45 kHz)`.
  A given playitem is only used for validation: a mismatch with the derived PI aborts with exit code 2.
- An empty job file clears all marks (an empty section with length=2 / count=0 is kept);
  a time beyond the playlist duration aborts with exit code 2 and produces no output file.
- Only the PlayListMark section is rewritten: all other sections and bytes are preserved,
  the header's `PlayListMark_start_address` / `ExtensionData_start_address` are updated with
  the new section length, and after writing the section is re-read and every field compared,
  followed by a byte-for-byte check of everything outside the section.
- Entries are forced into ascending `(PlayItem, time)` order (unsorted input is sorted with a
  note); an empty pid or 0 is written as `0xFFFF` ("no specific elementary stream").

### 2.6 MPLS-level lossless trim (head / tail, `--trim`)

When you only want to drop an opening logo / distributor card / end credits, there is no need to re-encode:
th Blu-ray players start and stop by each PlayItem's `in_time` / `out_time`, so changing **only the playlist**
trims video, audio and subtitles (including the two SSIF views of a 3D disc) together while menus, multi-track
and multi-subtitle structure stay untouched:

```
# cut 5 minutes from the head and 2 minutes from the tail; write to another folder (source is read-only)
BDTool.exe --trim "X:\disc\BDMV\PLAYLIST\00001.mpls" "X:\disc\BDMV\CLIPINF" ^
           "Y:\build\BDMV\PLAYLIST\00001.mpls" 300000 120000 trim.txt

# re-read to confirm the new duration / chapter times
BDTool.exe --marks "Y:\build\BDMV\PLAYLIST\00001.mpls" check.txt
```

- **In-point snapping**: `in_time` must be an EP_map entry point (IRAP), otherwise playback may show
  artifacts or stutter. The target in-point is snapped to the closest EP_map entry that is not later than
  the requested time; the report shows both times and the snap loss. If no entry exists, the tool stops with
  an error and lists the candidates instead of guessing. EP_map PTS is quantised to 512 ticks, so the in-point
  is exact to 5.69 ms and may be up to one keyframe interval earlier than requested.
- **Seamless branching**: head/tail cuts are mapped on the playlist timeline and may fall into any PlayItem;
  fully trimmed PlayItems are removed from the PlayList section, boundary PlayItems get their in/out adjusted,
  and a new first PlayItem that had `connection_condition=5/6` (seamless with the removed predecessor) is
  normalised to 1.
- **Chapter marks**: marks outside the kept range are dropped, kept ones move earlier (`mark_time_stamp` is a
  clip-internal PTS and is not rewritten) and PlayItem references are renumbered; the report lists every mark.
- **Guards**: multi-angle discs are refused. When the playlist carries SubPath or PlayItem-indexed extension
  blocks (2.1/2.2 of 3D, 1.1/3.1 of PiP, ...), trimming is only allowed inside the boundary PlayItems (no PI is
  removed), where SubPath/extension bytes stay byte-identical; only 3.5 (HDR static metadata, index-independent)
  may be kept while PlayItems are removed.
- **Self-check**: the result is written to a temporary file first and re-read (PlayItem count/in/out, timeline
  duration, mark fields, SubPath/extension bytes, header addresses); on any mismatch the temporary file is
  deleted and nothing is produced (exit code 2).

### 2.7 Auto chapters (black / silence → chapters, `--autochapters` / `--autochapters-apply`)

Self-made, merged or trimmed discs often have no chapters; retail discs can be checked with the same tool
("are the chapters on story beats?"). It scans black frames (`blackdetect`) and silence (`silencedetect`,
optionally scene cuts), snaps candidate points to CLPI EP_map entry points and writes PlayListMark:

```
# 1) Detect only: preview table + a --marks-set-compatible job file (the disc is not touched)
#    Pass --mpls to map the times onto the real playlist timeline (PI numbers included)
BDTool.exe --autochapters "X:\disc\BDMV\STREAM\00006.m2ts" "X:\disc\BDMV\CLIPINF" ^
           auto_job.txt auto_report.txt --mpls "X:\disc\BDMV\PLAYLIST\00001.mpls"

# 2) Write into a copy (source disc read-only): either --marks-set, or --autochapters-apply in place
BDTool.exe --autochapters-apply "Y:\build\BDMV\PLAYLIST\00001.mpls" ^
           "X:\disc\BDMV\STREAM\00006.m2ts" "X:\disc\BDMV\CLIPINF" auto_apply.txt

# 3) Re-read to confirm
BDTool.exe --marks "Y:\build\BDMV\PLAYLIST\00001.mpls" check.txt
```

- **Candidates**: the point after a black interval (`black_end`, where the picture returns) is a candidate;
  it gets the highest confidence when a silence ends within 2 s; unpaired black ends are candidates too;
  silence-only candidates default to ≥2 s (`--silence-only-min`, short dialogue gaps are not scene boundaries);
  `--scene` adds scene-cut candidates (points within 0.75 s are de-duplicated).
- **EP_map snapping**: each candidate snaps to the nearest entry point (earlier one on ties); if that is farther
  than `--snap-max` (2 s), the previous entry is used when within `--snap-fallback` (10 s). Candidates with no
  entry point nearby are dropped and listed — **the tool never writes a non-IRAP time**. The report gives the
  snap loss per chapter in milliseconds.
- **Minimum gap / first chapter**: the first chapter is always 00:00:00 (`--first-offset` shifts it later, e.g.
  to skip an intro), adjacent chapters are ≥60 s apart (`--min-gap`), closer ones are merged by confidence, and
  candidates snapping to the same entry point are de-duplicated. A preview table (time / source / snap loss) and
  the list of dropped candidates are printed.
- **Two ways to write back**: `--autochapters` only writes the job file (`type|playitem|time|pid|duration`, the
  same format as `--marks-set`); `--autochapters-apply` backs up `<mpls>.bak` (`.bak2`… if taken), lets
  `PlaylistMarks.Write` verify every byte outside the mark section, then re-reads all times like `--marks` and
  compares them with the generated plan.
- **Works with `--trim`**: a trimmed playlist starts later inside the clip; when `--mpls` /
  `--autochapters-apply` is used, candidates before the new PI in-point are dropped, the first chapter still
  starts at the new 00:00:00 and the other times are shifted onto the new timeline.
- Speed: a 1h49m / 24 GB 1080p feature takes ~3–4 min for the black pass plus ~1.5 min for silence
  (CPU decode at ~40× realtime); only the mark section is written, M2TS/CLPI are untouched.
- Limitations: see "5. Known limitations".

### 2.8 Whole-timeline subtitle shift (SUP / PGS)

When subtitles are half a second to a few seconds off, `--sup-shift` moves every
timestamp of an existing SUP forward or backward — no subtitle rebuild needed:

```
# Delay all subtitles by 1.5 s (positive = later, negative = earlier)
BDTool.exe --sup-shift "C:\subs\zh.sup" "C:\subs\zh_shift.sup" +1500 shift.txt

# Advance all subtitles by 3 s; display sets that would land at/before time 0 are dropped as a whole
BDTool.exe --sup-shift "C:\subs\zh.sup" "C:\subs\zh_shift.sup" -3000 shift.txt

# Read the result back with the existing command (resolution / frame rate / segments / duration)
BDTool.exe --sup sup_job.txt
```

- **Display sets are handled as a unit, never segment by segment**: a display set starts with
  PCS (0x16) and ends with END (0x80), with WDS (0x17) / PDS (0x14) / ODS (0x15) in between.
  If any shifted timestamp in the set (including a non-zero DTS) ends up ≤ 0, the whole set —
  PCS and ODS together — is dropped; dropping just the PCS while keeping the ODS would leave
  the decoder holding stale state and corrupt later display sets.
- PTS is mandatory on every segment and is always shifted; DTS=0 means "no separate DTS for
  this segment" (common on PDS / END) and stays 0, while non-zero DTS values are shifted with
  PTS so the intra-set decode/presentation relationship is preserved.
- Segment bytes (`[type][size][data]`, the same granularity `PgsReader` exposes) are copied
  verbatim; the output is written in ascending display-set start PTS (stable sort, so the
  segment order inside each set is unchanged).
- The file is read back immediately after writing: segment count conserved, every segment
  byte-identical to the source, PTS monotonic. For an offset of 0 the output is additionally
  verified byte-identical to the input (matching MD5).
- A non-numeric offset / a missing input file / an output path equal to the input → exit code 2
  and no output file is produced (data is written to a temp file and only renamed after the
  self-check passes).
- Synthetic-data self-test coverage: `--selftest` group I.

### 2.9 UHD subtitle HDR palette conversion (`--sup-hdr`)

HDR10 UHD discs expect subtitle palettes encoded in **BT.2020 + PQ (SMPTE ST 2084)** with a reference white
around 203 nits. Putting an SDR (BT.709/601) palette into a UHD disc makes players interpret it as PQ, so
subtitles come out dim or colour-shifted. `--sup-hdr` rewrites only the Y/Cr/Cb bytes of PDS segments —
the bitmap, alpha, PTS/DTS, ODS and segment structure are preserved:

```
# Defaults: 203-nit reference white, 1000-nit container peak, BT.2020 primaries
BDTool.exe --sup-hdr "C:\subs\zh.sup" "C:\subs\zh_hdr.sup" hdr.txt

# Optional: change reference white / peak; --bt709 keeps the BT.709 primaries and only applies PQ
BDTool.exe --sup-hdr in.sup out.sup hdr.txt --ref-white 203 --peak 1000 --bt709
```

Conversion math (same as SubtitleEdit's `BluRaySupPalette.Rgb2YCbCrHdr / PqEncode`, Apache-2.0):

1. Limited-range YCbCr → R'G'B' (0..1). Source matrix follows SubtitleEdit: PCS height < 720 → BT.601, otherwise BT.709;
2. `linear = R'^gamma` (BT.1886 approximation, default 2.4);
3. BT.709 → BT.2020 primaries (0.6274/0.3293/0.0433 …), multiplied by the reference white in nits;
4. PQ inverse EOTF per component (`m1=2610/16384`, `m2=2523/32`, `c1=3424/4096`, `c2=2413/128`, `c3=2392/128`),
   then the BT.2020 NCL matrix to YCbCr (0.2627/0.6780/0.0593, Cb/1.8814, Cr/1.4746);
5. Quantize as `Y = 16 + y*219`, `Cb/Cr = 128 + c*224`; linear light above `--peak` is clamped and counted.
   With `--bt709` the BT.709 matrix is kept (0.2126/0.7152/0.0722, Cb/1.8556, Cr/1.5748) and only PQ is applied.

- Transparent entries (index `0xFF` or `T < 14`) are kept byte-identical; every PDS in an epoch is converted, and the
  same index with different colours in different PDS segments is converted separately.
- A **byte-level structural self-check** runs before writing: file length, segment count, segment headers
  (PTS/DTS/type/len), ODS bytes and alpha/index/T must be identical; only non-transparent Y/Cr/Cb may change.
  The report lists palette entries / converted / clamped counts, the white point and the output Y distribution.
- Measured: a 1080p Chinese SUP (1,165 display sets / 834 PDS / 123,992 entries) → 118,010 entries converted,
  0 clamped; all 20,552,326 ODS payload bytes are byte-identical and nothing outside the palette changed.
  The retail UHD "Kiki's Delivery Service" Japanese subtitles use a white Y=136 (0x88, ≈148 nits); the default
  203-nit output gives Y=143 (0x8F, ≈201 nits), while `--ref-white 150` reproduces Y=136 exactly.
- Self-test coverage: `--selftest` group Q (Q1 PQ white point / Q2 round-trip ΔE / Q3 transparent entries /
  Q4 grayscale monotonicity / Q5 peak clamping).

### 2.10 Version check / online self-update

```
# Check only (no download, does not touch the installation): exit 0 = up to date,
# 1 = update available, 3 = check failed
BDTool.exe --check-update --lang en

# Force a refresh (ignore the 6 h cache)
BDTool.exe --check-update --force

# Check + download + install (foreground progress; --yes skips confirmation)
BDTool.exe --update --yes
```

**Data source (API → Atom fallback)**

1. The GitHub REST API comes first: `GET https://api.github.com/repos/694185819/BDTool/releases/latest`,
   using `tag_name` and the first `*-win-x64.zip` in `assets[]` (with GitHub's `digest`, which
   allows a sha256 check).
2. If the API fails (403/429 rate limit, timeout, network error, unparsable response) the checker
   **automatically falls back to the unthrottled `https://github.com/694185819/BDTool/releases.atom`**:
   it takes the newest `<entry>`, whose `<title>` is the tag (confirmed via the
   `<link rel="alternate" href=".../releases/tag/<tag>">` target), then derives the asset name
   `BDTool-<tag>-win-x64.zip` and the URL
   `https://github.com/694185819/BDTool/releases/download/<tag>/BDTool-<tag>-win-x64.zip`.
3. Reports/logs state the source: `Source: GitHub API` / `Source: Atom (API rate-limit fallback)` /
   `Source: cache (Xs ago)`. Atom provides no digest, so the sha256 check is skipped, but the HTTP
   status, Content-Length / real length, the zip structure and the embedded `BDTool.exe` are
   still verified.

**Result cache (6 hours)**

- The last **successful** check (time, latest version, source, asset name/URL/size/digest,
  release notes) is written to `%APPDATA%\BDTool\settings.txt` using the existing
  `ReadSetting/WriteSetting` key-value mechanism (other settings are untouched).
- If the last check is **less than 6 hours old** the cached result is used and **no network
  request is made** (both the CLI and the GUI startup check use the cache);
  `--check-update --force` or a manual "Check Updates" click forces a refresh. Failures
  (rate limit / offline) are not cached, so a failure is never mistaken for a fresh check.
- The cache only stores "what the latest version is"; whether it is an update is recomputed
  against the **running** version (a just-updated install never reports a false update).

**Failure classification (CLI exit code 3; non-blocking GUI status-bar hint)**

| Class | Detection | GUI hint |
|---|---|---|
| rate limited | API 403 / 429 (`X-RateLimit-Remaining: 0` / `Retry-After`), or Atom also 403/429 | Update check failed (rate limited): retry in 6 hours, or set `BDTOOL_GITHUB_TOKEN` |
| network unreachable | timeout, DNS, connection failure, SSL, 5xx | Update check failed (network unreachable): check your network and retry |
| repository/asset missing | 404 / 410, unparsable response | Update check failed (repository/asset not found): check the repository and release assets |

**GUI**: three seconds after startup the app checks once in the background (non-blocking; the
6 h cache is allowed, so a startup does not necessarily make a request). When a new version
exists, a highlighted "New version vX.Y.Z" button appears on the right of the toolbar; clicking
it opens a dialog with the current/latest version, the first 20 lines of the release notes, and
"Download & Update" / "Later" / "Skip This Version". While downloading, the status bar and
progress bar show the percentage; after the download is verified you confirm once more before
the app exits and installs. An automatic check failure is no longer log-only: once per startup
the status bar shows the classified reason and advice (non-blocking, no dialog).

**Update flow (the updater bootstraps itself)**

1. The main process copies **itself** to `%TEMP%\BDTool_update\updater_<pid>_<time>\`
   (single-file builds copy only the exe; framework-dependent builds copy the exe +
   `BDTool.dll` + `BDTool.deps.json` + `BDTool.runtimeconfig.json`).
2. It starts that copy with `--apply-update <zip> <install dir> --wait-pid <own pid>`, then
   exits. The updater is not inside the install directory, so the old `BDTool.exe` /
   `BDTool.dll` can be replaced.
3. The updater waits for the main process to exit (up to 60 s; on timeout it touches
   nothing), then: verifies the zip (contains `BDTool.exe`) → checks the target is writable /
   has enough free space → extracts to `<install dir>\.update_tmp` → moves the old
   **top-level files** to `.update_backup` (`settings.txt` and `*.log` are kept; subdirectories
   are left alone) → moves the new files in → ensures `BDTool.exe` is in place → launches the
   new version → removes the temp directory, the backup and the updater copy.
4. On any failure the new files are removed and the old files are moved back from
   `.update_backup` (rollback); the whole run is logged to `<install dir>\update.log`.

**Safety**

- Downloads go to `%TEMP%\BDTool_update\` and are first written as `.part`; the
  Content-Length, the GitHub release `digest` (`sha256:...`, skipped when absent — the Atom
  fallback has no digest) and the zip structure (must contain `BDTool.exe`) are verified
  before the file is renamed.
- Transient network failures are retried (up to 3 attempts); the check timeout is 5 s **per
  request** (a failed API attempt is followed by a 5 s Atom attempt, so at most about 10 s)
  and a single download attempt times out after 30 minutes.
- A non-writable target, not enough disk space, a corrupt zip, or running the updater from
  inside the target directory all abort with a clear message and leave the old version
  untouched.
- The updater copy is cleaned up after a successful run; stale copies older than one hour in
  `%TEMP%` are removed on the next update.

**Settings (`%APPDATA%\BDTool\settings.txt`)**

- `AutoCheckUpdate=0`: disable the automatic check at startup (the manual "Check Updates"
  button still works).
- `SkipVersion=v0.4.3`: skip that version so it is not offered again (written automatically
  by "Skip This Version").
- `UpdatePreserve=foo.txt;bar.dat`: extra file names to keep instead of deleting as old
  version files (semicolon/comma separated, optional).
- The check-result cache keys (`UpdateCheckTime` / `UpdateCheckTag` / `UpdateCheckVersion` /
  `UpdateCheckSource` etc.) are maintained by the program and normally need no manual edits;
  use `--check-update --force` to refresh (deleting those keys has the same effect).
- Optional environment variables `BDTOOL_GITHUB_TOKEN` / `GITHUB_TOKEN` / `GH_TOKEN`: the
  unauthenticated GitHub API is limited to 60 requests/hour/IP; a token raises the limit and
  keeps the `digest` sha256 check. Without a token the Atom fallback still works, just
  without sha256.

**Install directory**: the update only deletes **top-level old files** (subdirectories are
left alone), but unrelated top-level files are replaced as old version files, so install
BDTool in a dedicated directory (the default `C:\BDTool`) and do not pile other programs or
assets directly into its top level.

### 2.11 Disc-structure check (`--refs`) and 3D extension diagnosis (`--mplsx`)

```
BDTool.exe --refs "X:\disc\BDMV" refs.txt     # index titles → movie objects/BDJO → playlists
BDTool.exe --mplsx "X:\disc\BDMV\PLAYLIST\00002.mpls" mplsx.txt   # dump ExtensionData
```

`--refs` follows the libbluray `index.bdmv` / `MovieObject.bdmv` / `BDJO` layouts:

- `index.bdmv`: FirstPlayback / TopMenu / each title's `object_type` (**1 = HDMV, 2 = BD-J**),
  the HDMV movie-object reference `id_ref`, or the BD-J BDJO name;
- `MovieObject.bdmv`: per object and command, `PlayPL / PlayPL_PI / PlayPL_PM / LinkPI` are
  decoded with the playlist number taken from the 32-bit `dst`; register operands get a static
  GPR data-flow evaluation (MOVE/ADD/SUB…), runtime-only targets are labelled dynamic; title
  playlists are resolved through `JumpObject/CallObject/JumpTitle/CallTitle` reachability;
- **BD-J discs**: recognised when the index has an `object_type=2` title or `BDMV/BDJO` /
  `BDMV/JAR` have content. The report says explicitly that playlist references come from the
  BDJO `accessible_playlists` (and the Java app inside the JAR), not from MovieObject, and
  distinguishes `access_to_all_flag=1` (all playlists accessible, not statically enumerable)
  from an explicit list — BD-J playlists are no longer misreported as "not referenced by any
  movie object".

`--mplsx` is a read-only dump of the MPLS ExtensionData blocks:

- `2.1 STN_table_SS`: per-PlayItem table length, primary video (MVC dependent view), PG entry
  count/flags (`is_SS_PG / is_top_AS / is_bottom_AS / offset_sequence_id`), IG entries (3D menu
  eyes) and tail alignment;
- `2.2 SubPath entries extension`: sub-path type and SubPlayItem clips;
- `3.5 Static metadata`: UHD HDR type plus maxCLL / maxFALL;
- with no extension segment it reports "no ExtensionData" instead of pretending the playlist is 3D.

> Write-side safety boundary (see "Known limitations"): appending a subtitle to a 3D playlist
> also updates the 2.1 PG array; if the 2.1 shape cannot be fully parsed with the known layout,
> `--apply2` / `--inject3d` subtitle injection **refuses** instead of writing a possibly broken disc.

---

### 2.12 Track extraction (`--extract` / `--extract-pid` / `--extract-all`)

Extract tracks from a disc into standard files (the source disc stays read-only; everything is
streamed, no whole-file reads):

```
# One track by playlist (cropped to each PI's in/out, PTS mapped onto the playlist timeline)
BDTool.exe --extract "X:\disc\BDMV" 00001.mpls 1200 "C:\out\00001_1200_jpn.sup" extract.txt

# A whole track directly from one m2ts (kind auto-detected: PMT first, then PES payload sniffing)
BDTool.exe --extract-pid "X:\disc\BDMV\STREAM\00001.m2ts" 1100 "C:\out\main.ac3" ac3.txt

# Every track of a playlist into a directory (<mpls>_<pid>_<language>.<ext>; each clip scanned once)
BDTool.exe --extract-all "X:\disc\BDMV" 00001.mpls "C:\out\tracks" all.txt
```

Output formats: PGS → `.sup` (PG + PTS + DTS + segments; parses with `--sup` / `SupFile` /
`PgsReader`); AC-3 → `.ac3`, E-AC-3 → `.eac3` (raw ES); DTS / DTS-HD MA → `.dtshd`
(140-byte `DTSHDHDR` + `STRMDATA` + `NAVI-TBL`; parses with `--dtsinfo` / `DtsFile`);
TrueHD / MLP → `.thd` (raw AU stream; the AC-3 companion substream `0F 81 76` on the same PID is
dropped); LPCM → `.wav` (proper WAV header, big-endian → little-endian, Blu-ray channel order
restored to WAV order); H.264 / HEVC → `.h264` / `.hevc` (Annex-B raw ES).

Every extraction is re-read with the project's own parsers (frame/AU/display-set counts, duration,
major sync CRC …) and the report lists byte counts, duration and the read-back verdict. PGS display
sets that straddle a range boundary are either completed or dropped as a whole — never half-written.

In the GUI, selecting a track and clicking "Extract Selected Track…" is equivalent to `--extract`
(default name `<playlist>_<PID>_<language>.<ext>`, progress in the status-bar progress bar).

---

## 3. Job file format

`--apply2`:

```
SRC_M2TS=   source m2ts (point at the .ssif for the 3D path)
DST_M2TS=   output m2ts
SRC_MPLS=   source playlist
DST_MPLS=   output playlist
SRC_CLPI=   source CLPI
DST_CLPI=   output CLPI
PI=         PlayItem index (0-based, default 0)
REMOVE=     PIDs to remove, comma-separated hex (optional)
SUB=        PID|language|delay_ms|subtitle file path   (repeatable)
AUD=        PID|language|delay_ms|audio file path      (repeatable)
AUDPAIR=    PID|language|delay_ms|TrueHD path|AC3 path (repeatable; both streams interleaved into the same PID)
REPORT=     report file path (default: apply2.txt)
OVERWRITE=  1 to allow overwriting an existing output file (default: refuse — preflight aborts with exit code 2 when the output exists)
```

`--iso`: line 1 source directory, line 2 ISO path, line 3 volume label, line 4
log path.

`--inject3d` (KEY=value; SUB/AUD/AUDPAIR may repeat; omit PID or write 0 to use `PID=`):

```
SRC_BDMV=   source disc BDMV directory (read-only)
DST_BDMV=   working BDMV directory (output is written here; same-named files are overwritten)
MPLS=       playlist file name, e.g. 00001.mpls
PID=        default new PID (hex)
SUB=        PID|language|delay_ms|subtitle file path   (repeatable)
AUD=        PID|language|delay_ms|audio file path      (repeatable)
AUDPAIR=    PID|language|delay_ms|TrueHD path|AC3 path (repeatable; both streams interleaved into the same PID)
REMOVE=     existing PIDs to remove, comma-separated hex (optional)
```

`--marks-set` (one mark per line, `|`-separated; `#` at line start or inline for
comments; pid / duration may be empty):

```
type|playitem|time|pid|duration
  type      1 = chapter, 0 = link point
  playitem  PlayItem index (0-based); empty = derive from time, filled = validate (mismatch → exit code 2)
  time      playlist-timeline time: HH:MM:SS.mmm or 90 kHz ticks
  pid       entry_ES_PID in hex (optional; empty or 0 → FFFF, meaning "no specific elementary stream")
  duration  mark duration in 90 kHz ticks (optional → 0; the native 45 kHz value is ×2 here)
```

---

## 4. Supported formats

| Kind | Support |
|---|---|
| Video | H.264 / HEVC (including UHD HDR10; the Dolby Vision enhancement layer is passed through only) |
| Audio injection | AC-3 / E-AC-3 / DTS / DTS-HD MA (the `.dtshd` container header is stripped automatically) / TrueHD (`.thd` `.truehd` `.mlp`) / TrueHD + AC-3 companion pair (`AUDPAIR`, two substreams on one PID) |
| Subtitle injection | SUP (PGS) |
| Track extraction | PGS → `.sup`; AC-3 → `.ac3`; E-AC-3 → `.eac3`; DTS / DTS-HD HRA / MA → `.dtshd` (DTSHDHDR + STRMDATA + NAVI-TBL); TrueHD / MLP → `.thd`; LPCM → `.wav`; H.264 → `.h264`; HEVC → `.hevc` (raw Annex-B ES). `--extract` crops to the playlist PI in/out points and maps PTS onto the playlist timeline; the result is re-read for verification |
| Subtitle HDR palette | `--sup-hdr`: SDR (BT.709/601) → BT.2020 + PQ (only the Y/Cr/Cb bytes of PDS segments change, 203-nit reference white by default; see workflow §2.7) |
| Subtitle conversion | via `sub2sup/` (requires `PYTHONPATH=src`) |
| 3D | SSIF (MVC) can be injected: the 2D path injects the m2ts, the 3D path re-interleaves the SSIF from the new m2ts plus the original dependent view (same new PID set; base view matches the m2ts packet for packet, dependent view preserved as-is) |

Language codes must be 3-letter ISO 639-2 (`zho` / `jpn` / `eng`); anything else
falls back to `und` when written.

---

## 5. Known limitations

```
· The MVC interleaver for 3D discs is not rebuilt: subtitle/audio tracks can be
  injected into SSIF, but the video cannot be changed
· SSIF re-interleaving relies on the disc structure "two source streams
  interleaved in 6144-byte blocks": block boundaries are inferred from
  view-specific PID switch points aligned to 32 records (6144 bytes). If a disc
  uses a different interleave unit, or has an extreme structure where a whole
  block carries only system packets, the report raises warnings (block length not
  a multiple of 32 / alternation broken) — in that case inject the 2D path only
· After injection the base block budgets are scaled proportionally to the packet
  count (block boundaries shift by at most ~0.1% versus the original; block
  limits / alternation / 6144-byte alignment are preserved). Re-interleaving an
  unmodified disc is byte-identical to the original SSIF
· The final extent of a re-interleaved SSIF may be a partial interleave unit (the
  injected base m2ts packet count is not necessarily a multiple of 32); this does
  not affect demuxing
· 3D MPLS extension data: when the PG count gets +1, 2.1 (STN_table_SS) is updated in step
  (PG entry inserted, table length / 32-bit alignment / extension block length / block addresses /
  ext_pos fixed); 2.2 and 3.5 are preserved byte for byte. If the 2.1 shape cannot be fully parsed
  with the known layout (IG section / tail alignment / counts inconsistent with the base STN),
  subtitle appending is refused and points at --inject3d; for playlists that carry 2.1, deleting
  primary video / subtitles / menus / DV is refused too (only audio-type deletions are allowed).
  STN append/remove is always refused when PiP subtitles are present
  (number_of_PiP_PG_textST_stream_entries_plus > 0)
· Playlist marks (--marks-set) only rewrite the PlayListMark section; references to chapter numbers inside
  menus (IG) or MovieObject are not checked or rebuilt
· Lossless trimming (--trim) changes only the playlist: CLPI / EP_map / M2TS are never rebuilt. The in-point is
  snapped to the CLPI EP_map entry quantised to 512 ticks (5.69 ms), so the actual in-point may be up to one keyframe
  interval earlier than requested (the report shows the snap loss); when there is no EP_map entry before the requested
  time, the tool stops with an error instead of guessing
· --trim refuses multi-angle discs. Playlists carrying SubPath or PlayItem-indexed extension blocks (3D 2.1/2.2, PiP
  1.1/3.1, ...) may only be trimmed inside the boundary PlayItems (no PI removal; SubPath/extension bytes unchanged);
  only 3.5 (PlayItem-index independent) is kept while PlayItems are removed. If a SubPlayItem syncs to a removed PI the
  trim is refused (no guessing of SubPath semantics)
· When --trim removes whole PlayItems it renumbers sync_PlayItem_id in SubPaths and normalises the new first PlayItem
  connection_condition to 1. Chapter / PlayListMark numbering moves earlier; references in index.bdmv / MovieObject /
  IG menus are neither checked nor rewritten, so chapter numbers should be reviewed manually
· Auto chapters (--autochapters / --autochapters-apply) are heuristic, not "story understanding": black/silence only
  captures a subset of scene boundaries (on a 1h49m anime feature, 8 of 20 retail chapters were found within 15 s),
  and dialogue/action-heavy material produces extra candidates; review the preview table (time / source / snap loss)
  and tighten with --silence-only-min / --min-gap / --scene before writing back
· Time mapping: only with --mpls (or the --autochapters-apply positional mpls) are the times mapped onto the real
  playlist timeline; with just an m2ts + CLPI the job file uses the clip's first EP_map entry point as time 0, which is
  directly usable only when the playlist is a single PlayItem whose in_time equals exactly that entry point
· Seamless-branching / multi-PlayItem playlists: chapters are generated only for the PlayItems that reference that
  m2ts (the report warns about the rest); multi-angle PlayItems are refused. Snapping to EP_map entry points carries
  the 512-tick (5.69 ms) quantisation error, and the reported snap loss is relative to the detected time
  (ffmpeg -copyts frame timestamps, usually <100 ms)
· Auto chapters only change the PlayListMark section: menus (IG), MovieObject and index references to chapter numbers
  or titles are not rebuilt or checked
· Detection speed follows decode speed (1080p h264 at ~40× realtime, UHD/HEVC slower); --autochapters-apply re-runs the
  detection every time, so for batches generate job files with --autochapters first and write them back with --marks-set
· Multi-entry seamless-branching discs: each entry playlist has to be split
  separately (--mplsall only handles playlists that reference clips which were
  already injected)
· DTS-HD MA injection has been verified lossless, but only MA streams that carry
  a core frame are supported
· The Dolby Vision enhancement layer (0x1015) is passed through, not parsed
· Menu (IG) editing has been removed
· Track extraction (--extract / --extract-pid / --extract-all) only demuxes, it does not decrypt:
  AACS / BD+ / bus-encrypted discs must be decrypted with another tool first. BD-J discs can be
  extracted (the tracks listed in the playlists are available), but the BD-J menus / JARs are not handled
· Track extraction does not support IG menus (0x91), text subtitles (0x92), MPEG-2 / VC-1 video or
  video codecs other than the MVC dependent view; --extract-all lists and skips unsupported streams
  (exit code 2 when something was skipped)
· Video extraction produces Annex-B raw ES (.h264 / .hevc) only: no container-level timing is
  written; when a playlist spans several PIs the PES payloads are concatenated and PTS is not part
  of the raw stream (use --epscan / ffprobe to derive the frame timeline)
· The extracted .dtshd container header is a minimal valid form (140-byte DTSHDHDR + STRMDATA +
  empty NAVI-TBL): third-party tools that rely on the optional DTS-HD header fields (CORE sample
  rate/bitrate, AUPR-HDR original sample count) may not find that information
· Subtitle range trimming decides by the PCS PTS; it may read up to 1 second past a PI out point so
  a display set crossing the boundary is completed (a PCS/ODS without END is never written)
· The SUP timeline shift (--sup-shift) only moves PTS/DTS: it does not check whether the
  shifted subtitles now match the picture, and it does not change the original relative
  timing inside a display set; display sets that fall at/before time 0 are dropped as a
  whole (no half display set is kept)
· The SUP HDR palette conversion (--sup-hdr) only rewrites palette colours, not the bitmap:
  as in SubtitleEdit, alpha is not linear-light compensated (semi-transparent AA edges mix in
  PQ space and look slightly brighter than in linear light); the reference white / peak are
  authoring parameters (retail UHD discs have been measured around a 150-nit reference white,
  use --ref-white to match a specific disc); the source matrix is inferred from the PCS height
  (<720 → BT.601), and BT.709 is assumed when no PCS is present
· Online update only replaces top-level files of the install directory: subdirectories the
  user added (tools/ etc.) are not deleted, but unrelated top-level files are treated as old
  version files and replaced
· Release binaries up to and including v0.4.2 were built before version injection, so their
  assembly version is still 0.2.0; from v0.4.3 on the version matches the tag
· Automatic update requires a `*-win-x64.zip` asset on the GitHub release; releases without
  that asset must be downloaded manually
· The unauthenticated GitHub API is limited to 60 requests/hour/IP; when rate-limited the
  check fails (GUI silent, CLI exit code 3) — set a token environment variable to raise it
```

---

## 6. Source layout

```
src/Engine/
  M2tsSplicer.cs    track injection core (192-byte record copy + insert + PMT maintenance; AUDPAIR dual-substream interleaving)
  TrueHdFile.cs     TrueHD / MLP parsing (streaming frame table + 16-bit checksum of every major sync + parameter consistency)
  TrueHdVerify.cs   post-injection TrueHD verification (PES structure / CRC / per-AU bytes / PTS step / ffprobe)
  DtsFile.cs        DTS / DTS-HD MA parsing (streaming, AU model)
  Ac3File.cs        AC-3 (full read / streaming parse)
  Eac3File.cs       E-AC-3
  FfmpegTool.cs     ffmpeg / ffprobe location and invocation (used by --mkac3)
  Ac3Creator.cs     --mkac3: TrueHD → AC-3 companion track + report verification
  SilentAc3.cs      --mkac3silent: ffmpeg-free silent AC-3 synthesis (frame BSI / dual CRC / read-back self-check)
  PgsReader.cs      SUP parsing
  TrackExtractor.cs track extraction (--extract / --extract-pid / --extract-all, GUI "Extract Selected Track"):
                    streaming 192-byte records → PES reassembly per PID → subtitle/audio/video sinks;
                    PGS→SUP, DTS-HD→DTSHDHDR container, TrueHD drops the AC-3 companion, LPCM→WAV with
                    channel-order/endianness restoration; PES PTS range cropping, playlist PI in/out
                    mapping, post-write read-back verification
  SupFile.cs        SUP information
  SupShift.cs       SUP timeline shift (PCS…END display-set grouping, whole-set shift/drop, read-back self-check)
  PgsHdrPalette.cs  --sup-hdr: SDR palette → BT.2020 + PQ (ST 2084) palette, only PDS Y/Cr/Cb bytes change;
                    reference-white/peak clamping, transparent-entry preservation, byte-level structural self-check
  EpScan.cs         EP_map scan (H.264 + HEVC, cross-packet AU state machine)
  ClpiRebuild.cs    CLPI rebuild
  ClpiAdjust.cs     CLPI fine-tuning
  MplsParser.cs     playlist parsing
  MplsExtensions.cs MPLS ExtensionData parse/rebuild + read-only base PlayItem layout
  StnTableSs.cs     STN_table_SS (2.1) parsing / PG entry append / 32-bit alignment and length fix
  MplsExtDump.cs    --mplsx: dump of the 2.1 / 2.2 / 3.5 extension blocks
  NavParser.cs      index.bdmv / MovieObject.bdmv / BDJO parsing + MovieObject static data flow
  ReferenceScan.cs  --refs: title → movie object/BDJO → playlist, clip → playlist references
  BdmvWriter.cs     MPLS/CLPI writing (STN append/remove; 2.1 sync, secondary-reference renumbering,
                    pre/post-write self-checks)
  MplsTrim.cs       MPLS-level lossless trim (--trim): PlayItem in/out + mark shift/drop; in-point snapping to CLPI EP_map IRAP;
                    branching across PlayItems with PI removal; SubPath sync id renumbering / extension guards; re-read verification
  SceneScan.cs      auto-chapter candidate detection (--autochapters): ffmpeg blackdetect / silencedetect / scene output
                    parsing, "black end + following silence end" pairing, confidence scoring, near-point de-duplication;
                    -copyts keeps PTS in the same domain as EP_map
  ChapterGenerator.cs candidates → PlayListMark: EP_map entry snapping (nearest + previous-entry fallback), minimum-gap
                    merging, same-entry de-duplication, first chapter 00:00:00 / --first-offset; playlist-timeline
                    mapping, preview table, job-file read/write
  PlaylistMarks.cs  PlayListMark (chapters) read/write: 14 bytes per entry, only the mark
                    section + header addresses change, everything outside is byte-verified
  BuildRunner.cs    build flow orchestration
  IsoRunner.cs      ISO packaging (drives ImgBurn)
  CompareReport.cs  build-vs-source comparison
  DiscDiagnosis.cs  disc structure diagnosis
  DualPathBuilder.cs 3D dual-path injection (2D inject into m2ts + 3D SSIF re-interleave, one-shot MPLS/CLPI update)
SsifRebuilder.cs  SSIF re-interleave (PID roles from PMT + block boundaries at view-specific switches + repack using the original 6144-byte block table; dependent view preserved as-is)
SsifCheck.cs      SSIF structure check (packet-level base view + ATS timeline + interleave blocks + dependent-view comparison)
  PlaylistTimeline.cs seamless-branching timeline mapping
  PlaylistInjection.cs seamless-branching subtitle splitting
  LanguageDetect.cs language detection
  UpdateChecker.cs  version check (GitHub releases/latest, version comparison, download + sha256/zip verification)
  SelfUpdater.cs    self-update replacer (bootstrap to %TEMP%, --apply-update, process wait, backup/rollback, update.log)
  M2tsProbe.cs / PgsReader.cs
  SelfTest.cs / SelfTest.Ext.cs  core algorithm self-test (including the N group for the structural fixes)
src/MainWindow.xaml(.cs)  GUI
src/App.xaml.cs           command-line entry point
```

---

## 7. External dependencies

```
ImgBurn/ImgBurn.exe           ISO packaging
sub2sup/sub2sup-main/         SRT/ASS → SUP (py -3 app_main.py, requires PYTHONPATH=src)
ffmpeg (PATH / C:\ffmpeg\bin) --mkac3 TrueHD decoding + AC-3 encoding (auto-detected via PATH, the program directory, and common install locations)
ffprobe (same locations)      optional third-party identification for --thdverify / post-injection self-check (when missing that step is skipped with a warning; the other checks still run)
tools/IGEditor etc.           Reference tools (GUI, not used by automation)
```

---

## 8. Third-party components

- **sub2sup** — subtitle conversion to SUP (SRT/ASS/VobSub → PGS). The complete
  source is vendored under `sub2sup/sub2sup-main/` and keeps its original
  license (MIT — see `LICENSE` in that directory). Copyright remains with the
  original authors.
- **ImgBurn** — ISO packaging. External dependency, not distributed with this
  repository; `--iso` invokes a local `ImgBurn/ImgBurn.exe`. Obtain it from the
  ImgBurn website and comply with its license.
- **IGEditor / Quick BD Menu / BD Demuxer Pro** — reference and research only.
  Not distributed with this repository and not used by any automated flow; they
  are excluded through `.gitignore` (`tools/`, the related archives and the
  extracted directories).

The code in this repository is released under the MIT license (see
[LICENSE](LICENSE)); see [CONTRIBUTING.md](CONTRIBUTING.md) for the build,
self-test and commit conventions.

---

## 9. Interface language (Chinese / English)

The UI supports two languages, Chinese and English, switchable at runtime, and
remembers your choice.

**GUI**

- The `语言 / Language` dropdown at the right of the toolbar (中文 / English)
  switches at any time: all visible text refreshes immediately, no restart
  needed.
- The choice is persisted as `UiLanguage=zh|en` in
  `%APPDATA%\BDTool\settings.txt` and reused on the next start (the same file
  also holds `LastOutput` and `Sub2SupSrc`).
- On first start (no saved preference yet) it follows the system locale:
  Chinese when `CultureInfo.CurrentUICulture` is Chinese, English otherwise.

**Command line**

- The language used by `--help` / `--version` follows the `--lang zh|en`
  argument or the `BDTOOL_LANG` environment variable; the default is Chinese.
  It affects only the current process and does not write the settings file.

```
BDTool.exe --help                      # Chinese
BDTool.exe --help --lang en            # English
BDTool.exe --version --lang=en         # English
set BDTOOL_LANG=en && BDTool.exe --help
```

**Scope**

- Bilingual: all GUI-visible text (buttons / column headers / hints / status bar
  / UI-flow messages in the log), `--help`, `--version`.
- Still Chinese: report file contents, engine-level technical details in the log
  (raw output of BuildRunner / IsoRunner / the individual parsers), and engine
  data values (playlist names, enum values such as `主视频` — only the displayed
  text is translated, the data itself is unchanged).

**Adding UI text**

- All strings live in `src/Localization/Strings.cs` (a `key → (Chinese,
  English)` dictionary plus language persistence).
- Give the element an `x:Name` in XAML, then assign by key in
  `MainWindow.ApplyLanguage()`.
- Chinese data values coming from the engine layer (disc type, stream ownership,
  …) are display-translated through `Strings.Display()` without changing the
  data.
