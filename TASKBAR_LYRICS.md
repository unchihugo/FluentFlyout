# Taskbar Lyrics (Fork Feature Documentation)

This fork extends **FluentFlyout** with a 2-line synced **Taskbar Lyrics** widget next to the Windows taskbar media widget and visualizer. It supports word-by-word karaoke highlighting, album-art-matched colors, rhythm-aware line breaking, automatic speed scaling for slowed/sped-up tracks, and a dedicated Settings page.

---

## Architecture & Key Files

| File | Responsibility |
| --- | --- |
| `FluentFlyoutWPF/Models/LyricsModels.cs` | Data records: `LyricWord` (`Text`, `TimeSeconds`, `EndTimeSeconds`, `IsBackground`), `LyricLine`, and `LyricsResult`. |
| `FluentFlyoutWPF/Classes/Services/LyricsService.cs` | Multi-provider synced lyrics fetcher, title/artist normalization, LRC/TTML/YRC/KRC parsers, variation detection, auto-scaling, and bounded 64-entry cache. |
| `FluentFlyoutWPF/Controls/TaskbarLyricsControl.xaml` / `.xaml.cs` | 2-line taskbar UI, monotonic playback clock, VSync render loop, word-by-word karaoke gradient fill, cover-color contrast adjustment, vertical slide/fade transitions, and DP line breaker. |
| `FluentFlyoutWPF/Windows/TaskbarWindow.xaml` / `.xaml.cs` | Hosts `TaskbarLyricsControl` on `WidgetCanvas`, computes Left/Right/Center placement & `SetWindowRgn`, forwards track/timeline updates, and runs a 500 ms SMTC sync poll when lyrics are active. |
| `FluentFlyoutWPF/Pages/TaskbarLyricsPage.xaml` / `.xaml.cs` | Dedicated Settings page (linked from the sidebar, `HomePage` dashboard grid, `TaskbarWidgetPage`, and the lyrics bar's right-click menu). |
| `FluentFlyoutWPF/ViewModels/UserSettings.cs` | Persisted `TaskbarLyrics*` properties serialized to `%AppData%\FluentFlyout\settings.xml`. |
| `FluentFlyoutWPF/Classes/Utils/TextMarquee.cs` | Reattaches its `TranslateTransform` in `Update()` when switching back from karaoke mode to scrolling LRC mode. |

---

## Lyrics Provider Waterfall

`LyricsService.FetchSyncedLyricsAsync` queries providers strictly in order so **word-synced** formats are preferred over line-synced formats. Only synced lyrics are returned for the taskbar widget.

1. **Lyrics Plus (Word/Line, rotating mirrors)**
   - Calls `GET {endpoint}/v2/lyrics/get?title=...&artist=...&source=apple,lyricsplus,musixmatch,spotify,musixmatch-word` (plus `&duration=...` when known).
   - Rotates across 6 mirrors with a **3 s per-mirror timeout**, remembering the last working mirror index in `_preferredLyricsPlusIndex`:
     - `https://lyricsplus.atomix.one`
     - `https://lyricsplus.binimum.org`
     - `https://lyricsplus-seven.vercel.app`
     - `https://lyrics-plus-backend.vercel.app`
     - `https://lyricsplus.prjktla.workers.dev`
     - `https://lyricsplus.prjktla.my.id`
   - Parses `syllabus[]` (`time / 1000.0` and `duration / 1000.0` → `EndTimeSeconds`).
2. **Better Lyrics (TTML / LRC)**
   - Calls `GET https://lyrics-api.boidu.dev/getLyrics?s=...&a=...&d=...`.
   - Parses TTML with `XDocument.Parse(ttmlString, LoadOptions.PreserveWhitespace)` so spaces between `<span begin="..." end="...">` word elements are preserved (while normalizing XML indentation newlines/tabs to single spaces and trimming trailing whitespace on the final word).
   - Falls back to `ParseLrc` if the response provides `lyrics` instead of `ttml`.
3. **NetEase Cloud Music YRC (Word)**
   - Searches `GET https://music.163.com/api/search/get/web?s=...&type=1&limit=5` with `Referer: https://music.163.com/`.
   - Filters candidates by strict artist matching and duration tolerance (`±10 s`), then fetches `GET https://music.163.com/api/song/lyric?id={id}&lv=1&yv=1&tv=1`.
   - Parses `[lineStartMs,lineDurMs]` and `(wordStartMs,wordDurMs,0)word` tokens into `LyricWord` entries.
4. **SimpMusic (Line LRC)**
   - Searches `GET https://api-lyrics.simpmusic.org/v1/search?q=...&limit=5`, filters by strict artist match, and checks `syncedLyrics` directly or via `GET /v1/{videoId}`.
5. **LRCLIB Exact (Line LRC)**
   - Calls `GET https://lrclib.net/api/get?artist_name=...&track_name=...`, verifies `IsArtistMatch`, and parses `syncedLyrics`.
6. **LRCLIB Search (Line LRC)**
   - Calls `GET https://lrclib.net/api/search?q=...`, strictly filters by artist, and scores candidates on synced vs. plain, artist match, variation tag match, duration proximity, and title match.
7. **KuGou (KRC Word → LRC Line)**
   - Searches `mobileservice.kugou.com/api/v3/search/song` (duration tolerance `±8 s`), resolves candidates by hash (fallback: keyword), and skips instrumental markers (`纯音乐`, `请欣赏`).
   - Downloads `fmt=krc` first, verifies the 4-byte `krc1` header, XOR-decodes the payload with the 16-byte KRC key, decompresses via `ZLibStream`, and parses `<offsetMs,durMs,0>word` tokens.
   - Falls back to `fmt=lrc` (Base64 UTF-8 decoded, metadata lines filtered out) if KRC is unavailable.

### Timeouts, Filtering & Caching
- Per-provider timeout: **5 seconds** (per-mirror timeout for Lyrics Plus: **3 seconds**).
- `IsArtistMatch` normalizes punctuation/apostrophes and splits multi-artist strings (`,`, `&`, `+`, `/`, `and`, `ft.`, `feat.`, `featuring`, `with`, `x`) so false matches from unrelated artists are rejected.
- In-memory FIFO-bounded cache of **64 entries**, keyed by normalized `title|artist|roundedDurationSec`.
- **Localized instrumental notices**: Common Chinese/provider placeholder notices (e.g., `纯音乐`, `纯音乐，请欣赏`, `没有填词`, `暂无歌词`, or standalone `Instrumental`) are detected by `LyricsService.IsInstrumentalNotice(...)` and overwritten in `TaskbarLyricsControl` with the localized `TaskbarLyricsInstrumentalText` resource matching the app's active language setting (across all 29 `Dictionary-*.xaml` files). Switching the app language refreshes the displayed text immediately.

---

## Variation Detection & Timestamp Auto-Scaling

Slowed, nightcore, and sped-up edits often don't have dedicated synced lyrics entries. `LyricsService` handles them automatically in three steps:

### 1. Title Parsing (`ParseSongTitle`)
1. Strips streaming/video junk in brackets or after `-` (e.g., `(Official Music Video)`, `[HD]`, `[4K]`, `[Explicit]`).
2. Strips release edition tags (e.g., `(2024 Remaster)`, `[Deluxe Edition]`, `(Original Mix)`).
3. Strips featured-artist suffixes (e.g., `(feat. ...)`, `- ft. ...`).
4. Detects variation tags in `(...)`, `[...]`, or after `-`:
   - **`"sped up"`**: `sped up`, `speed up`, `speedup`, `nightcore`, `fast version`, `pitch up`
   - **`"slowed"`**: `slowed`, `slowed + reverb`, `slowed down`, `daycore`, `pitch down`, `reverb`
   - **`"other"`**: `remix`, `vip`, `acoustic`, `live`, `instrumental`, `cover`, `radio edit`, `extended mix`
5. Produces `ParsedSongTitle(BaseTitle, VariationTag, VariationType, IsVariation)`.

### 2. Two-Phase Lookup
- **Phase 1 (Exact variation):** If `IsVariation` is true, queries the providers using variation-qualified titles first (e.g., `Song (Slowed)`, `Song - Slowed`, and cleaned artist variants). For LRCLIB Search, matches must either include the variation tag or match duration within `±10 s`.
- **Phase 2 (Base song fallback):** If Phase 1 finds nothing (or the track is standard), searches using `BaseTitle` with both full and primary artist names.

### 3. Proportional Timestamp Scaling (`ScaleLyrics`)
If Phase 2 matched a base song for a **`"sped up"`** or **`"slowed"`** track and SMTC reported `durationSeconds > 0`:
1. **Determine original duration (`origDur`)**:
   - Uses `result.OriginalDurationSeconds` if the provider returned it.
   - Otherwise estimates `origDur = lastLyricTime / 0.88` (assuming the final lyric appears near ~88% of the song).
2. **Compute ratio**:
   $$\text{factor} = \frac{\text{durationSeconds}}{\text{origDur}}$$
   - Example: a 3:00 (`180 s`) song slowed to 3:36 (`216 s`) yields `factor = 1.20`.
3. **Safety bounds**:
   - Only scales when `0.4 <= factor <= 2.2` and `|factor - 1.0| >= 0.05` (outside `(0.95, 1.05)`).
4. **Rescale all timings**:
   - Multiplies every `LyricLine.TimeSeconds` (excluding `0` and `>= 9000` sentinels) by `factor`.
   - Multiplies every `LyricWord.TimeSeconds` and `LyricWord.EndTimeSeconds` by `factor`, so both line switches and per-word karaoke fills stretch/compress to match playback.
   - Tags `Provider` with `(Auto-scaled Sped Up X.XXx)` or `(Auto-scaled Slowed X.XXx)` in the logs.

> **Limitation:** Auto-scaling assumes a constant speed ratio across the entire track. If a slowed/sped-up upload also adds a long custom intro or outro silence, use the **Lyrics Sync Offset** slider (or right-click `-250 ms` / `+250 ms`) to fine-tune alignment.

---

## Playback Synchronization

Windows SMTC (`GlobalSystemMediaTransportControlsSessionTimelineProperties`) behaves inconsistently across players (some leave `LastUpdatedTime` stale on pause/resume or focus changes, or emit spurious `0` positions). `TaskbarLyricsControl` uses an authoritative local clock modeled after the `terminal` project's `SysMonitor.py`:

- **Track change initialization**: `MainWindow` passes the new session's actual `durationSeconds` and `positionSeconds` directly into `TaskbarWindow.UpdateUi` → `TaskbarLyrics.UpdateTrack`, preventing the previous track's duration from leaking into the new track's lookup or auto-scaling.
- **Initial SMTC sync per track** (`!_hasInitialSmtcSync`):
  - Projects `projected = rawPos + snapshotAge` when playing and `0 <= snapshotAge <= 86400` seconds (matching `SysMonitor.py`), clamped to track duration.
  - Anchors `_playbackPosSeconds` and `_anchorTimestamp = Stopwatch.GetTimestamp()`.
- **Subsequent updates for the same track**:
  - Ignores `LastUpdatedTime`-only refreshes so stale player snapshots cannot pin the clock at `t=0`.
  - Snaps only on genuine seeks/position advances: `rawPos > 0 && Math.Abs(rawPos - _lastRawSmtcPosSeconds) > 0.3` (adding `snapshotAge` only when `0 <= snapshotAge <= 2.0 s`).
  - On play/pause transitions, freezes or re-anchors at the current monotonic position.
- **Background SMTC poll**: `TaskbarWindow` runs a lightweight `500 ms` `DispatcherTimer` only while the widget, lyrics, and visible lyrics are all active, catching seeks from players that don't always emit `OnAnyTimelinePropertyChanged`.
- **VSync rendering**: Subscribes to `CompositionTarget.Rendering` only while lyrics are loaded, enabled, and playing (automatically unsubscribing when paused, stopped, cleared, or unloaded for zero idle CPU).

---

## Karaoke Rendering, Colors & Transitions

- **Typography**:
  - Current / outgoing line: `FontSize="15"`, `FontWeight="SemiBold"`, `Height="21"`.
  - Upcoming preview line: `FontSize="11.5"`, `FontWeight="Normal"`, `Opacity="0.55"`, `Height="16"`.
  - Small taskbar mode collapses to the single current line (`Height="28"`).
- **Per-word karaoke fill**:
  - Each word renders as its own `Run` inside `CurrentLyricText`.
  - Sung words use `_sungBrush`, unsung words use `_unsungBrush`, and the currently sung word sweeps left-to-right via a 4-stop `LinearGradientBrush` (`0.08` soft feather).
  - Non-word-synced tracks (and tracks with karaoke disabled) fall back cleanly to line-level display with `TextMarquee`.
- **Album-cover color matching**:
  - Reads `BitmapHelper.SavedDominantColors.Last()` (the same extracted color used by the taskbar visualizer), falling back to `MicaWPF.Brushes.SystemAccentColorTertiary`.
  - `EnsureReadableCoverColor` checks perceived luminance (`0.299R + 0.587G + 0.114B`) and blends dark colors toward white on dark taskbars (`lum < 0.55`) or bright colors toward `#1C1C1C` on light taskbars (`lum > 0.45`).
- **Directional transitions**:
  - When `TaskbarWidgetAnimated` is enabled, line/page switches run a clipped vertical slide + fade (`CubicEase EaseOut`): outgoing line `0 → ±14 px` (220 ms) + fade out (180 ms), incoming current line `±14 → 0 px` (260 ms) + fade in (240 ms), upcoming line `±10 → 0 px` (260 ms) + fade in (240 ms).

---

## Rhythm-Aware DP Line Breaker

Rather than sliding long karaoke lines horizontally (which blurs text and hurts readability), `BuildKaraokePages` splits long word-synced lines into **stationary pages** that fit inside `maxPageWidth = Math.Max(40, _textContainerWidth - 6)` — directly tied to your **Lyrics Width** setting.

It uses an $O(n^2)$ dynamic programming solver over prefix word widths with `EvaluateBreakCost(prev, next)`:

| Signal | Cost Adjustment | Purpose |
| --- | --- | --- |
| Mid-word syllable split (no whitespace between ASCII letters/digits/apostrophes) | `+500` | Prevents splitting inside a single word. |
| Quick vocal pair (`gap < 30 ms` & `IOI < 220 ms`) | `+65` | Keeps fast consecutive words together on the same page. |
| Fairly quick pair (`gap < 30 ms` & `IOI < 320 ms`) | `+25` | Mildly discourages breaking rapid phrasing. |
| Clear pause / breath (`gap >= 200 ms`) | `-55` | Strongly prefers breaking at vocal pauses. |
| Short pause (`gap >= 80 ms`) | `-25` | Good natural break point. |
| Punctuation / clause boundary (`,;:.!?—，。、！？；`) | `-45` | Prefers breaking after phrases/clauses. |
| Hanging short function word (`a`, `the`, `of`, `to`, `and`, `my`, `in`, ...) | `+18` | Avoids stranding weak words at the end of a page (unless already a pause/clause break). |
| Balance penalty | `60 + ((w - idealW) / maxW)^2 * 80` | Splits multi-page lines evenly. |
| Tiny orphan page (`fillRatio < 22%`) | `+45` | Prevents leaving a single short word alone on the last page. |

- **Upcoming preview parity**: Before a multi-page line begins, `NextLyricText` runs the upcoming line through `BuildKaraokePages` and previews `nextPages[0].DisplayText` so the preview matches the exact phrase that slides up. While singing Page 1, the preview shows Page 2.
- **Live reflow**: Changing **Lyrics Width** immediately re-wraps the active karaoke line and preview.

---

## Settings & Controls

All settings are under **Settings → Taskbar Lyrics** (and persisted in `%AppData%\FluentFlyout\settings.xml`):

| Setting | Property | Default | Range / Options |
| --- | --- | --- | --- |
| Enable Taskbar Lyrics | `TaskbarLyricsEnabled` | `true` | On / Off |
| Word-by-Word Karaoke | `TaskbarLyricsKaraokeEnabled` | `true` | On / Off |
| Lyrics Position | `TaskbarLyricsPosition` | `1` (Right) | `0` = Left, `1` = Right |
| Lyrics Width | `TaskbarLyricsWidth` | `280` | `150`–`600 px` (step `10`) |
| Lyrics Sync Offset | `TaskbarLyricsOffsetMs` | `0` | `-2000`–`2000 ms` (step `50`) + Reset button |

**Right-click context menu** on the taskbar lyrics bar provides quick `Lyrics earlier (-250 ms)`, `Lyrics later (+250 ms)`, `Reset offset`, and a direct link to **Taskbar Lyrics** settings.

---

## Build, Publish & Startup Setup

```powershell
# Close any running FluentFlyout instance first (single-instance mutex + exe lock).

# Build locally (GitHub Release unlocks taskbar features without Store license):
dotnet build FluentFlyoutWPF\FluentFlyout.csproj -c "GitHub Release" -p:Platform=x64

# Or publish to a stable folder for daily use & startup:
dotnet publish FluentFlyoutWPF\FluentFlyout.csproj -c "GitHub Release" -r win-x64 --self-contained false -o "$env:LOCALAPPDATA\FluentFlyoutCustom"
& "$env:LOCALAPPDATA\FluentFlyoutCustom\FluentFlyout.exe"
```

To replace an older Microsoft Store / MSIX install:
```powershell
Get-AppxPackage *FluentFlyout* | Remove-AppxPackage
```
Then open **Settings → System → Run at startup** inside the published app (toggle OFF then ON if already enabled) so Windows updates the `HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\FluentFlyout` path to `%LocalAppData%\FluentFlyoutCustom\FluentFlyout.exe`.

### Debugging Lyrics Lookups
Check `%AppData%\FluentFlyout\logs.*.txt` for `[Lyrics]` entries showing which track was queried, whether a variation was detected, which provider succeeded (`Lyrics Plus (...)`, `Better Lyrics`, `NetEase YRC`, `SimpMusic`, `LRCLIB`, `KuGou KRC`, or `KuGou`), and whether timestamp auto-scaling was applied.
