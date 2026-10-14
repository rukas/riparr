# Plan: AI-assisted disc identification

Companion to [PLAN.md](PLAN.md) / [PROGRESS.md](PROGRESS.md). Goal: when DiscDB doesn't know a disc,
Riparr gathers evidence about every title and an AI model proposes names (main feature, episodes,
trailers, featurettes, junk) so the user stops opening VLC to work out which title is which.

## Principles

1. **Riparr gathers the evidence, AI interprets it.** Everything deterministic (playlist graph, disc
   files, frames) is plain code, useful even with AI turned off. The model only classifies and names.
2. **One OpenAI-compatible client, many backends.** Gemini first via its OpenAI endpoint; OpenAI and a
   local model server later are a base-URL + key + model change, not new code.
3. **Everything Riparr needs ships inside the Riparr image.** No sidecar containers are required. New
   runtime pieces are an apt package (`ffmpeg`) and NuGet packages (OpenAI SDK, Whisper.net). The one
   deliberate exception is a local LLM: users point Riparr at a server they already run (Ollama,
   llama.cpp `llama-server`, LM Studio…), because that box is usually shared with other apps and
   Riparr shouldn't own a GPU-hungry model.
4. **AI proposes, the user confirms.** Proposals pre-fill the existing identify/promote UI with a
   confidence and a reason. Auto-apply is opt-in, off by default.
5. **Send the minimum.** Downscaled contact sheets, short text snippets, metadata. Never video, full
   audio or full subtitle tracks, never BD-J code. Show the user what a request will send. Decryption
   stays entirely inside MakeMKV.

## Where it fits in today's flow

Scan → DiscDB match → rip mapped titles straight to the library, **or** (no match) rip to `/identify`
staging → user plays titles via the `MediaEndpoints` VLC links → names them → promote. AI slots into
the second path: after the identify rip, an **Identify assistant** proposes names for the staged titles.
The playlist graph (phase 1) also improves the first path, by default-deselecting play-alls and duplicates.

## Format differences that shape the design

| | DVD | Blu-ray |
|---|---|---|
| Main problem | naming extras | ~100+ playlists, few distinct (Greatest Showman: 142 playlists / 99 clips) |
| Dedup / play-all / region-intro / branching | rarely needed | essential: from segment maps |
| Menu map | IFO + menu-VOB nav packs (button → title), best-effort | BD-J menus can't be driven; unencrypted hints instead (`META/DL/bdmt_*.xml`, `BDMV/JAR` xml/properties/strings/PNGs, authoring labels like `SF_SPEC_01`, `SF_Juke_07`, `FPL_MainFeature`) |
| Frames | after rip (ffmpeg on MKV) | after rip only (m2ts is AACS-encrypted) |
| Subtitles | VobSub bitmaps (sometimes CC text) | PGS bitmaps, so OCR is the only route |
| Worst case | VM-indirected menu jumps | decoy playlists (same length, scrambled segment order), so defer to DiscDB/user |

**Docker caveat:** disc-file evidence (IFO, `bdmt`, JAR) needs the disc mounted, which is the same
limitation as content hashing today (`DiscStructureReader` via `/proc/mounts`). It works natively on
Windows. In Docker it's absent unless the host mounts the disc, so every phase must degrade gracefully
without it. A user-space UDF reader (e.g. DiscUtils) opening `/dev/sr0` directly is a possible later
spike (UDF 2.50 support for Blu-ray is the open question).

---

## Phases

Each phase is roughly one session/PR, is independently useful, and ends with build + tests green
and a `PROGRESS.md` entry.

### Phase 0: Spike (short)

- [x] Verify Gemini's OpenAI-compatible endpoint (`https://generativelanguage.googleapis.com/v1beta/openai/`)
      from .NET with the official `OpenAI` SDK through `Microsoft.Extensions.AI.OpenAI` (`IChatClient`):
      image as base64 data URI, structured output (`response_format` json_schema), current Flash-tier
      model name, tokens per 3×3 contact sheet.
- [x] Confirm the `ffmpeg` package in the `aspnet:10.0` runtime base (it is **Ubuntu 24.04 noble**, not
      Debian: ffmpeg 6.1.1 from `universe`; image build itself unverified, no Docker on the dev box), plus
      frame extraction speed on a real DVD and Blu-ray rip.
- [x] Capture MakeMKV robot output for the two reference discs (*Dennis the Menace Strikes Again* DVD,
      *The Greatest Showman* Blu-ray) as mock fixtures for later tests.
- [x] Record decisions (library, model, image size) at the bottom of this file.

Spike harness: `tests/Riparr.Tests/AiIdentifySpike.cs` (opt-in, no-ops without env vars; run
instructions in its header). Fixtures: `tests/Riparr.Tests/Fixtures/Robot/*.txt` (robot output at
`--minlength=20` and `0`, drive serials scrubbed) and `Fixtures/DiscFiles/*.tsv` (each disc's file
list), pinned by `ReferenceDiscFixtureTests`.

### Phase 1: Playlist graph (no AI, no new deps) — done 2026-10-12

- [x] **Parser fix:** `SegmentMap` now comes from TINFO **26** (`ap_iaSegmentsMap`; 33 is
      `ap_iaOrderWeight`, always `"0"`). Same format TheDiscDB stores (`"50,51"`, `"1071"`), checked
      against live releases. `TitleMatcher` tier 2 only matches when the map picks out exactly one
      title (DVD maps are cell numbers, `"1"` on nearly every extra; BD duplicates share maps).
- [x] TINFO **49** → `LocalTitle.Comment` (Blu-ray authoring label; shown in the Review grid, Blu-ray
      only since a DVD's is just `B1`). TINFO **24** → `LocalTitle.OriginalTitleId`: TheDiscDB stores a
      DVD title's `sourceFile` as that number (`"02"`), so tier 1 now matches DVDs exactly.
- [x] Issue #37: known-informational MSG 3xxx codes no longer land in `DiscInfo.Errors`.
- [x] `Riparr.Core/Evidence/PlaylistGraph.cs` → `TitleRole` per title: `Distinct`, `PlayAll`,
      `Duplicate`, `RegionVariant`, `BranchCut`, `Decoy`. Blu-ray by clip ids, ignoring clips ≤10s once
      their length is known (learned from single-clip titles, then by subtraction); DVD by duration +
      size (duplicates ±1s/±0.1%, play-alls = a run of consecutive titles summing to it). Safety rules:
      play-all children must be playlists (never bare `.m2ts` clips, or a multi-clip feature becomes a
      "play-all"); a region variant needs a known-short (≤2 min) differing lead-in, otherwise it's an
      alternate cut and stays selected; shared-clip comparisons are by duration when known, so
      episodes sharing an intro + credits aren't variants.
- [x] Tests: Greatest Showman (5 play-alls, 14 duplicates, 30 distinct at min20), Dennis DVD (all
      distinct despite every map being `"1"`), synthetic region/branch/decoy/TV/DVD cases, and a mock
      scan-pipeline test.
- [x] UI: `TitleRoleBadge` in both Review tables (reason as tooltip) + authoring label next to the
      playlist; Track B default-unticks redundant titles (play-all/duplicate/region variant) and gains
      "Keep distinct only". Track A keeps DiscDB's mapping as the default. Decoys are badged, not unticked.
- [x] Rip-to-identify = Track B's default selection, so it rips distinct titles only.

### Phase 2: Disc file reader (no AI) — done 2026-10-12

`DiscStructureReader` now also returns `DiscHints` (mount-root based, so it shares hashing's Docker
caveat; a re-scan without a mount keeps the hints already on the `ReleaseDisc`). Parsing is pure Core
behind `IDiscFileSource` (`FileSystemDiscSource` resolves paths case-insensitively for Linux mounts).

- [x] Blu-ray (`BluRayHintsReader`): `bdmt_*.xml` → title, set number/count, thumbnail paths + sizes.
      BD-J: printable runs from `BDMV/JAR/**` `.bin/.properties/.txt`, XML leaf values as `Key=Value`,
      `name` attributes; `<image name>` + PNG file names as menu image names. Deduped, capped (400/300),
      noise-filtered (chapter marks, hex ids). `.jar` archives and `BDMV/BACKUP` skipped. Greatest
      Showman yields its working name ("Greatest Showman FD", "Disc 1"), playlist labels and track role
      tags (`eng_ACOM_` commentary, `eng_ADES_` audio description, `eng_SCOM_`, `eng_STRI_` trivia).
      Note: MakeMKV already names a Blu-ray from `bdmt`, so the title adds little to the release name;
      set number/count is surfaced on the Review screen ("disc 1 of 2").
- [x] ~~Spike: can authoring labels in the project `.bin` be tied to playlist/clip numbers?~~ Mostly
      answered by phase 0: MakeMKV already exposes them per title as TINFO 49 (see phase 1).
- [x] DVD (`DvdNavigationReader`): title table (title set, set title, chapters, angles, length from
      the title's PGC), menus per domain (VMGM + each VTSM; entry kinds root/title/chapter/…), buttons
      from the nav pack of the first VOBUs of each menu cell (via the VOBU address map, so only a few
      sector reads), with coordinates and decoded actions: `PlayTitle` (JumpTT / JumpVTS_TT /
      JumpVTS_PTT, VTS-relative numbers mapped to disc titles), `OpenMenu` (LinkPGCN), else `Other` +
      raw hex. One hop: a button opening a button-less menu whose commands make exactly one direct jump
      (intro → feature) resolves to that title. Dennis: root "Play" → title 1 via menu 8; special
      features → titles 8/9/10/11; scene selection → chapters 1-12. Review rows show "Menu: …".
- [ ] → phase 3: DVD menu still frames. Dennis's menu VOB **video is CSS-scrambled** (1380 scrambled
      PES packets; only nav packs are clear), so stills only work on discs with unscrambled menus.
      Jacket JPEGs: copy into the phase-3 evidence store at scan time (paths/sizes are recorded now).

### Phase 3: Contact sheets (adds `ffmpeg` to the image) — done 2026-10-12

- [x] Dockerfile: `ffmpeg` on the runtime apt line (noble, 6.1.1). Native: `Tools:FfmpegPath` (Settings →
      MakeMKV → Other tools), else PATH; ffprobe next to it. Health page shows the ffmpeg version.
- [x] `IFrameExtractor` / `FfmpegFrameExtractor`: 9 frames (8 across the body, 1 at ~end-5s; short titles
      spread wider), letterbox crop chosen from `cropdetect` at 25/50/75% (least aggressive suggestion,
      only when it removes ≥8%), 320px tiles, 3×3 `tile`. Plan/args are pure (`ContactSheet`) + tested,
      plus a real-ffmpeg test on a generated letterboxed clip.
- [ ] Branch-cut-specific frames (differing segments only) and "skip the main feature": not done — sheets
      are cheap (0.3-1.5s) and useful to the user too, so every completed title gets one.
- [x] `ContactSheetService`: `{DataPath}/evidence/{releaseId:N}/discNN/titleNN.jpg`, flag
      `ReleaseTitle.HasContactSheet`; served at `/api/media/{release}/{disc}/{title}/sheet.jpg`;
      thumbnails on the naming grid + "Make contact sheets" (for rips made before this existed).
- [x] Generated after an identify rip (`RipJobWorker` post-step, off the drive queue, never fails a rip).
- [x] `EvidenceJanitor` prunes evidence of promoted/deleted releases (startup + hourly) instead of hooks
      in every delete path.
- [ ] DVD menu stills: Dennis's menu video is CSS-scrambled; not attempted. Blu-ray jacket JPEGs not
      copied yet (paths/sizes are in the hints).

### Phase 4: AI identify via Gemini (first AI feature) — done 2026-10-12

- [x] Settings → AI: Enabled, Provider (Gemini/OpenAI/Custom presets → base URL, default model, RPM),
      API key (password field; blank = `GEMINI_API_KEY`/`OPENAI_API_KEY`), Model, Reasoning effort
      (default low), Requests/min, Auto-apply confidence (blank = off). Billing-tier note for Gemini.
- [x] Core: `ReleaseEvidence`/`TitleEvidence` (graph role, authoring label, DVD menu summary, sheet,
      audio langs, disc hints, TMDB candidates), `TitleObservation`, `TitleProposal` (Riparr's type
      vocabulary + keep flag), `IdentificationResult` (tokens, requests, trace), `IDiscIdentifier`.
- [x] `OpenAiCompatibleIdentifier` on `IChatClient`: stage A per distinct title (play-alls/duplicates
      skipped), 4 in flight, per-endpoint+model pacer; stage B text-only per release. json_schema,
      fence-stripping + one retry on bad JSON, 429/5xx retried after `retryDelay`, redundant titles
      forced keep=false, a skipped duplicate inherits its original's proposal.
- [x] Prompts embedded: `Identify/Prompts/identify-title.v1.md`, `identify-disc.v1.md`.
- [x] UI: "Suggest names" → preview ("will send N images (~X KB) + metadata to Gemini (model)") → Send;
      fills blank names only (`ProposalApplier`), confidence chip + reason tooltip, "use …" link.
- [x] Proposals persisted on `ReleaseTitle.Proposal` (model, prompt version, confidence, created).
- [x] Health: provider reachable + model listed (`/models`, Gemini ids are `models/…`).
- [x] Tests: fake `IChatClient`; prompt/title description golden test; dev-only eval = `riparr-eval`.
- [x] Opt-in auto-apply after the identify rip's sheets (AI enabled + confidence threshold).

### Phase 5: Subtitles and speech, for TV episode ordering — done 2026-10-12

- [x] Subtitle sampling (`SubtitleSampler`): bitmap tracks (PGS/VobSub) → 6 cues spread over the title,
      each rendered over its frame, bottom third, stacked; sent as a 2nd stage-A image and transcribed
      into `dialogue`. Text tracks read directly (SRT dump). Finding: ffmpeg's sub2video only renders
      when driven by the same input's decoded video, and filtering that video first (drawbox/lutyuv)
      drops the subtitle layer — so strips keep the picture behind the text. Seek with `-ss` 2s ahead.
- [x] Only for episodic releases (MediaType Series, or ≥2 distinct 18-70 min titles) and titles ≥3 min;
      `ReleaseTitle.SubtitlesSampled`, files next to the sheet (`.subs.jpg` / `.subs.txt`).
- [x] Whisper.net 1.9.1 in-process (`WhisperSpeechTranscriber`): `Ai:SpeechModel` (blank = off),
      2.5-minute 16 kHz mono window from 30% in, ggml model downloaded once into `{DataPath}/models`.
      Used only when a title has no subtitles. Verified 2026-10-12 with `base.en` (148 MB, downloaded in
      seconds) on a subtitle-free 10-min cut of the Dennis feature: ~15 s CPU per 150-s window on this
      box, accurate dialogue; sound tags "(upbeat music)" / "[laughs]" and "♪ lyrics ♪" lines are
      stripped (`DialogueOnly`). The transcript reaches stage B and the model cites it.
- [x] `ITmdbClient.GetSeasonAsync` (episode number, name, runtime, overview); stage B gets
      `tmdb_episodes` for Series releases with a TMDB id (season from titles → disc name → 1) and a rule
      to match by dialogue first, then order/length with lower confidence.
- [ ] No TV disc on hand: episode matching is unit-tested only. Further TV-episode ideas are being
      tried separately, outside this plan.

### Feature flags — added 2026-10-12

Settings → **Features** (`Features:*`, env-lockable like every setting): Playlist analysis, Disc labels
and menus, Contact sheets, Dialogue samples, plus the AI switch (same key as the AI tab). Defaults: the
four local helpers on, AI off. Scans always compute the playlist roles, labels and hints (cheap, local),
so those two switches act on display/selection/AI evidence and flip live on a scan already on screen
(Home redraws on options change); contact sheets, dialogue samples and AI are stopped at the source when
off. Dialogue samples also require AI enabled (they only feed it). Bug fixes (segment map, #37, cleared
number settings) are not flagged.

### riparr-eval (validation tool) — added 2026-10-12

`app/tools/Riparr.Eval` (see its README): `capture` saves a disc's robot output, file list and hints as
a fixture; `run` executes the whole pipeline on a folder of rips and writes report.md + report.json
(full trace) + sheets, optionally scored against TheDiscDB (content hash / UPC) or a truth file.

### Phase 6: MCP endpoint + skill (optional, for agent-driven sessions)

- [ ] `ModelContextProtocol.AspNetCore` mounted at `/mcp` in the same app (no extra container).
      Tools: `list_drives`, `scan`, `get_evidence`, `get_proposal`, `set_title_names`, `start_rip`,
      `promote`, `submit_discdb` (always requires explicit confirmation).
- [ ] Skill (`.claude/skills/riparr-identify/SKILL.md`) reusing the phase-4 prompt rules.

### Phase 7: External local model server (later)

Riparr does **not** bundle or manage an LLM. The user runs their own OpenAI-compatible server
(typically an Ollama container on the same Unraid box, shared with other apps) and Riparr connects to it.

- [x] Settings → AI → Model is a dropdown of the provider's `GET /models` list (filtered to models that
      could name titles), with "Other…" for any id. "Custom" covers Ollama, llama.cpp `llama-server`,
      LM Studio, vLLM, etc. (done 2026-10-12)
- [ ] `Ai:Provider = Ollama` preset: `Ai:BaseUrl` defaults to `http://<host>:11434/v1`, API key
      optional/blank.
- [ ] Capability handling: local servers vary. Probe once (and cache) whether the model accepts images
      and `response_format` json_schema. Fall back to `json_object` or prompt-only JSON plus strict
      validation/retry. A text-only model can still run stage B while stage A stays on cloud or is skipped.
- [ ] Keep stage-A prompts small (one contact sheet, narrow question) so 4–8B vision models (Qwen3-VL
      ~8B Q4, Gemma 3 4B on an 8 GB card) cope. Configurable request timeout and concurrency (default 1
      for local, since a shared GPU shouldn't be flooded).
- [ ] Mode setting: Local only / Local first with cloud fallback (low confidence goes to cloud) / Cloud only.
      Lets stage A and stage B use different providers if useful.
- [ ] Docs: how-to for an Ollama container on Unraid (NVIDIA driver plugin, `--runtime=nvidia`, pin the
      driver and Ollama versions on Pascal cards since CUDA 13 dropped Pascal).
- [ ] Whisper stays in-process (phase 5, CPU). Optional GPU later via `Whisper.net.Runtime.Cuda12`
      (Pascal-compatible), which needs the NVIDIA runtime flags on the Riparr container itself.

### Phase 8: Several episodes in one title (split by chapter)

Some TV DVDs only carry episodes joined together: one title holds 2–4 episodes back to back, with no
per-episode title to rip. Today the user rips it and splits it by hand in MKVToolNix. Goal: Riparr
notices, proposes where each episode starts, and splits the ripped file losslessly, so each episode is
named, promoted and stored on its own.

**What TheDiscDB can hold.** One item per title (one name/type/season/episode); an item's `Chapters`
are only chapter *names*, not episode ranges (checked in `TheDiscDb/web`: `DiscFileItem`,
`SummaryFileParser`). So the split is Riparr-local: the contribution still describes the whole title
(named after its episodes, typed Episode with the first one's number), and the parts live only in the
library.

**Key fact.** Episode boundaries on a DVD sit on chapter marks (each episode is its own program/cell
run), and chapter marks sit on keyframes. So the question is never "where in the video", only "which
of these 6–30 chapter marks", and the split is a stream copy (seconds, lossless, no re-encode).

Evidence, cheapest first. Each layer works alone; later ones only refine the earlier answer.

1. **Is this title several episodes?** (scan-time, no rip needed) A title of a Series release (or an
   episodic-looking one) whose length is ~k× the episode length: TMDB season runtimes when known,
   else the median of the release's other episode-length titles, else k from 2..6 where every part is
   18–70 min (the boundary signals decide). Never a title the playlist graph already calls a play-all
   (its episodes exist separately, so it's redundant, not something to split).
2. **DVD episode menu** (scan-time, exact): the menu reader already decodes buttons that jump to
   (title, chapter). A menu whose buttons start this title at k distinct chapters, including chapter 1,
   with k ≪ the chapter count, is an episode menu: those chapters *are* the episode starts. (A scene
   selection menu jumps to every chapter; it's told apart by covering consecutive chapters.)
3. **Chapter times** (post-rip, ffprobe): exact start of every chapter in the ripped MKV.
4. **Boundary signals** (post-rip, local ffmpeg, a ±20 s window per chapter mark, no AI): black frames
   (`blackdetect`) and silence (`silencedetect`) at the mark, the length of the black/silent run, and
   subtitle silence. Act breaks fade to black too, so these signals rank, they don't decide.
5. **Duration fit:** parts should match the episode runtimes (TMDB per-episode when known, else equal
   parts). Usually decisive on its own once 3 and 4 exist: act breaks fall 8–12 min apart, episodes 22
   or 42–44 min.
6. **AI boundary check** (optional, vision): for the top candidate marks only, one 2×3 sheet (3 frames
   before the mark, 3 after) and a narrow question: "left: does an episode end here (end credits,
   closing logo, 'to be continued')? right: does one begin (recap, cold open, title sequence)?" Small
   enough for a local 4B vision model.

Choosing: score every set of k−1 chapter marks (dynamic programming over chapters): duration fit +
boundary signals + AI answers, with the menu answer taken as given when present. The result is a
proposal with a confidence and a plain reason ("menu: Episodes 1–2 start at chapters 1 and 7"; "fade to
black + 3 s silence at chapter 7, parts 43:58 / 44:12 match TMDB 44 / 44 min").

- [x] **8a Core (pure)** — done 2026-10-14: `Splitting/EpisodeSplitPlanner` (candidate check, typical
      episode length, DVD episode-menu starts, DP over chapter marks, confidence + reason) and the model:
      `ReleaseTitle.ChapterStarts` / `SplitProposal` / `Parts` (`TitlePart`). Marks are scored against the
      title's own marks, not absolute thresholds (see the findings below).
- [x] **8b Infrastructure** — done: `IEpisodeSplitTools` on `FfmpegFrameExtractor` (ffprobe chapters,
      `blackdetect` + `silencedetect` in a ±8 s window per mark, 3×2 mark picture, stream-copy cut with
      its own chapters from an ffmetadata file), `EpisodeSplitService` (detect after the identify rip's
      contact sheets, split, undo, dismiss). Part files: `…_t00.part1.mkv` next to the title.
- [x] **8c Release flow** — done: promotion moves parts (named as episodes) and cleans up the whole file;
      re-scans keep the split; deleting or moving a disc takes the part files; `/api/media/…/part/{n}` and
      `/mark/{chapter}.jpg`; `TitleSplit.SyncTitle` names the contribution title "A / B".
- [x] **8d UI** — done: proposal strip (count, lengths, chapters, reason, mark pictures; Split / Different
      chapters… / Not episodes), per-episode sub-rows, Undo split, "Split by chapter…" on long titles,
      "Find joined episodes" for rips made before this existed.
- [x] **8e AI boundary check** — done: `OpenAiSplitBoundaryJudge` + `split-boundary.v1.md`, the
      chosen marks plus runners-up only. Frames go to the provider only on "Find joined episodes" or after a
      rip with automatic suggestions on. Settings → Features → Episode splitting (default on).
- [x] **8f Read-error warning** — done: `UnreadTitles` compares the IFO title table with MakeMKV's
      titles (ignoring play-alls) and the Review screen + naming grid say what's missing and how many read
      errors there were. On the real Smallville S3 D1 scan: "title 4, 41:37; title 5, 43:58 … 5 read errors".
- [ ] Next: AI names for parts (contact sheet + dialogue per part, keyed `d1t00p1`, TMDB episode match).
- [ ] Later: remember a confirmed split by content hash + title, so a re-rip (or a DiscDB-matched rip
      of the same disc) splits without asking. Blu-ray: same approach by playlist marks, untested.

**Findings (real title: Smallville S01E02 + S01E03 DVD remuxes joined with their chapters, 89 min, 12
chapters).** Every act break fades to black (~2 s) and dips the sound (~1.2 s), so absolute thresholds
can't tell them from the episode change (4.5 s black, 4.1 s silence); relative to the title's own marks
it stands out. Lengths alone pick the wrong mark: the credits get their own 42 s chapter (6), which
splits the length more evenly than the real boundary (7). The layout cue (a mark right after a chapter
as short as the title's last one) and "black ≥ 8 s at the mark = credits rolling" fix it. 11 marks
measure in 4 s; the cut takes ~6 s per episode locally and matches the original episode files to within
a frame. Gemini (gemini-flash, low reasoning) scored the change ending 1.0 / beginning 0.95 and every act
break ≤ 0.05; it scores one-sided marks (credits starting, a title sequence after a cold open) high on
one side only, so the weaker side counts for half.

---

## Defaults chosen (change any of these)

- Auto-apply **off**; proposals always land in the review UI.
- Identify rips **distinct titles only** (after phase 1).
- Gemini key: billing-enabled tier recommended in the settings help.
- Contact sheets kept until the release is promoted, then deleted.

## Decisions log

Phase 0 spike, 2026-10-11. Evidence: 30 contact sheets from three real identify rips (Mouse Hunt DVD,
Fantastic Beasts DVD disc 1, Daddy's Home Blu-ray disc 1), each classified by five model configs.

- **Library:** `Microsoft.Extensions.AI.OpenAI` **10.10.1** (pulls `OpenAI` 2.14.0); code against
  `IChatClient`. Image = `DataContent(bytes, "image/jpeg")` (sent as a base64 data URI). Structured
  output = `ChatResponseFormat.ForJsonSchema(...)`, honoured by every Gemini model tried. Reasoning
  effort has no M.E.AI abstraction yet: set it via
  `ChatOptions.RawRepresentationFactory = _ => new ChatCompletionOptions { ReasoningEffortLevel = ... }`
  (`OPENAI001` experimental, suppress locally). Set `OpenAIClientOptions.NetworkTimeout` (default 100s
  is too short for slow local models).
- **Endpoint:** `https://generativelanguage.googleapis.com/v1beta/openai/` works as-is: `/models`
  lists ids, `/chat/completions` takes images + `json_schema`. Usage gotcha: **thinking tokens are
  billed but excluded from `completion_tokens`**; only `total_tokens` includes them. Persist and show
  `total` (or total − input − output as "thinking") when reporting cost.
- **Model (stage A default): `gemini-3.8-flash` with `reasoning_effort=low`.** Same labels as default
  thinking and as `gemini-3.1-pro-preview` on every sheet but naming detail, at ~2.4s and ~14 thinking
  tokens per call (vs 5.2s / ~410 at default effort, 7.4s / ~560 for Pro). Default effort also tends to
  invent specific featurette titles; stage B with TMDB/DiscDB context should do the naming, not stage A.
  - `gemini-3.5-flash-lite` (~1.0s, no thinking): fine on Blu-ray extras, but on the DVD it called
    4 of 5 letterboxed deleted scenes "trailer" and a static key-art menu loop "teaser". Keep it as the
    **free-tier/budget preset**, not the default.
  - `gemini-flash-latest` currently aliases 3.8 Flash; pin explicit ids so results don't drift.
  - Pro adds nothing for stage A; maybe worth trying for stage B later (text only, one call per disc).
  - `gemma-4-26b-a4b-it` (via Google, a proxy for phase-7 local models): ~270 image tokens, ~4.6s, but
    weak: called most featurettes "main_feature", hallucinated "Ratatouille", once wrapped JSON in a
    code fence, once timed out. Local stage A needs duration-aware prompting, strict validation and
    retry; it may be stage-B-only on small models.
- **Image size:** 3×3 tiles at 320px wide + 4px padding (968×548 for 16:9, 968×728 for 4:3), JPEG
  q≈4, 15–125 KB. Gemini 3.x charges a flat **~1,110 tokens per image** for both shapes (it budgets
  by media resolution, not pixels), so bigger tiles cost nothing extra there: revisit if OCR of small
  text needs it, but keep ≤~1000px for local models. Per title: ~1,260 input + ~100 output tokens, so
  a 30-title disc ≈ 38K in / 3K out with Flash-low.
- **Rate limits:** free tier is per project per model (seen: 3.8 Flash 5 RPM / 20 RPD, 3.5 Flash Lite
  15 RPM / 500 RPD, Gemma 4 30 RPM / 16K TPM). 429 bodies carry `quotaId`
  (`…PerProjectPerModel-FreeTier`) and `retryDelay`. 3.8 Flash's 20/day can't cover one disc on free
  tier; paid tier 1 had no limits hit at 60 RPM. Hence the phase-4 pacer + daily-budget items.
- **ffmpeg:** runtime base `aspnet:10.0` = **Ubuntu 24.04 noble** → `ffmpeg` 6.1.1 (universe), which
  has every filter used. Sheet extraction: **~0.3s per DVD title, ~1.5s per 1080p H.264 Blu-ray title**
  (9 inputs with `-ss` before `-i`, from local disk, ffmpeg 7.1 on Windows), independent of title
  length. Image build with ffmpeg not yet verified (no Docker here).
- **Fixtures:** both reference discs captured (`Fixtures/Robot`, `Fixtures/DiscFiles`). Greatest
  Showman: 118 titles at minlength 0, 49 at 20; Dennis: 12 / 8. DVD titles have no TINFO 16 (source
  file). Robot MSG 3xxx lines ("skipped, too short", "file added as title #N") are informational but
  fall in the parser's 2000–4999 issue range, so `DiscInfo.Errors` is never empty on real discs.
- **Not done:** no rips of the two reference discs exist (Greatest Showman's identify folder is
  empty), so the AI quality check used the three rips above instead. Rip their extras before phase 4's
  eval command.

### Evaluation runs (riparr-eval, 2026-10-12, gemini-3.8-flash @ low, prompts v1)

- **Dennis the Menace Strikes Again (DVD, 8 titles):** 9 requests, 17K tokens, 31s at 30 RPM. Feature
  named; 3 warning screens not-kept; its own trailer kept; Willy Wonka / Wizard of Oz video promos and
  the 1993 *Dennis the Menace* trailer correctly recognised as other films → not-kept. Matches the DVD's
  special-features menu (titles 8/10/11).
- **The Greatest Showman (Blu-ray, first 14 ripped titles):** 15 requests, 31K tokens. SF_SP_03-05
  recognised as trailers for *other* films (The Mountain Between Us, Goodbye Christopher Robin, Hidden
  Figures) → not-kept; SF_Trailer_01/02 kept as Theatrical Trailer 1/2; menu loops + Japanese piracy
  card not-kept; galleries, behind-the-scenes featurette and songs named sensibly.
- **The Greatest Showman (Blu-ray, all 29 ripped titles):** 30 requests, 62K tokens, 148s at 30 RPM. The
  nine SF_SF_Songs featurettes named after their songs from the title cards ("The Songs: This Is Me"…),
  SF_SPEC_01-05 as a consistent "The Spectacle: …" family, all five SF_SP sneak peeks identified by film
  (The Post, Ferdinand, Hidden Figures, …) and dropped, both theatrical trailers kept, galleries/menus/
  warnings handled. Same flow verified in the real UI on the Dennis release (preview → Send → 8 names
  filled, Library unticked for warnings/promos, Health shows "Gemini reachable").
- Neither disc is in TheDiscDB, so no automatic score yet; `--discdb` scoring needs a catalogued disc.
- Default pacing (10 RPM for the Gemini preset) makes a 30-title disc take ~3 min; a paid key can raise
  Settings → AI → Requests per minute.


## One-pass ripping — measured (2026-10-12)

`makemkvcon mkv … all` once instead of one run per title (each run rescans the disc). RipBatchPlanner picks it
when the unselected titles cost less to read than the scans saved; per-title track rules are merged into one
only when the union keeps exactly the same tracks on every title.

- DVD (Dennis, all titles): 12 min 37 s, byte-identical to per-title output.
- Blu-ray (Greatest Showman, Keep all 49 titles, 72.9 GB): MakeMKV 57:00, contact sheets done +2 min.
  Planner: one pass saves 48 scans (~42 min at 52 s each) → per-title would be ~99 min. Avg read ~21 MB/s
  (planner assumes 12, so it's conservative). Title 0 ripped both ways came out the same size to the byte,
  so the merged track rule matched the per-title one.
- Identify selection (30 distinct titles, skips ~30 GB of play-alls/duplicates) stays per-title; at the
  measured 21 MB/s it's roughly break-even, at the assumed 12 MB/s per-title wins.
