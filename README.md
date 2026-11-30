![MeetTape](assets/MeetTape.png)

# MeetTape

## About

Windows desktop app (Avalonia 12, ShadUI, .NET 10) for recording microphone (**Me**) and system playback (**Them**), importing local audio/video files and producing Markdown transcripts. Audio stays in local session folders; transcription can run offline or send audio to your configured API. Optional Summary sends transcript text to its separately configured API.

Copyright (C) 2026 OriApps. Licensed under GPL-3.0-only.

## Workflow

1. Open **MeetTape** from the Start menu, or run `MeetTape.exe`. Choose Light or Dark in the main window; Settings follows the selected theme. First use opens Settings. Select microphone/playback devices, meetings folder, FFmpeg and API stages. Newly entered API keys are hidden and stored in Windows user environment variables; prompts can be edited under **API & prompts**. Use **Browse** in **General** to choose the meetings folder or FFmpeg executable. Save applies settings without restarting; active capture keeps its streams and the next recording uses the changes.

   **Settings → Recording → Microphone processing (Me only)** offers **Windows Default** (unchanged recording behavior, including existing configurations) and **Windows Communications** (requests device-dependent Windows processing, potentially noise suppression, gain control and echo cancellation). The selected mode is saved per recording. This does not add processing to the `Them` loopback track, but Windows Communications can trigger system playback ducking: compare both tracks, especially quiet voices, before relying on it. Unsupported requests fail with a clear message; the app never silently falls back. No FFmpeg noise filtering is enabled by this setting.
2. Click **Start recording** → **Stop**. During recording, **Mute Me** temporarily saves silence instead of your microphone audio; click **Unmute Me** to include your microphone again. System playback (**Them**) continues recording and the tracks stay synchronized. This does not mute your microphone in the meeting app, and each new recording starts unmuted. Enter an optional title, then **Continue** or **Start next recording** to immediately record another meeting. Unfinished trimming remains available through **Name / Trim** afterward. If trimming is enabled, adjust the suggested shared interval using the time fields or sliders, then choose **Accept** to apply it or **Skip** to keep the whole recording. Closing the window hides it to the tray and keeps recording; **Exit** finalizes capture and saves background work.
   If an audio device disconnects while recording, the other track continues; MeetTape warns about missing audio and records silence on the unavailable track until capture resumes. Windows Default follows the new default endpoint. A specifically selected device may also switch to an available endpoint (preferably Windows Default) for the current recording only; future recordings still use the configured selection. Windows notifications announce a successful switch. A saved device interruption remains in Details, but does not change a completed recording's status. Real encoder/storage errors still stop the recording.
3. Follow session progress, retry/errors and resume paused work in the window. **Cancel processing** skips Name / Trim after Stop or stops processing the selected meeting, retaining its audio and checkpoints. Canceled work stays stopped after restart; use **Resume processing** or unfinished **Name / Trim** to continue explicitly. Right-click a meeting row or use its three-dot menu for files, Copy, Name / Trim, Resume, Summary, Cancel, Delete and full Details. Double-click opens its folder. Enable **Automatic Summary** in Settings / Processing to create Summary after transcription for new recordings. **Request Summary** also works with automatic mode off once a complete transcript exists.

Use **Import audio or video** in the meeting library to copy the first audio track from a supported local file (up to three hours) into a new meeting. The source is never modified. Exit cancels an in-progress import and waits for its cleanup. Imports have one mixed track, not separate microphone and playback tracks. Confirm or change the suggested meeting name, then accept or skip trimming if enabled. MeetTape starts the configured processing automatically after those choices.

Launching MeetTape again reopens its existing window and keeps that instance's recording or processing running.

To remove a saved meeting, select it and use **Delete recording** in the Meetings context menu. Confirm its title/date and the entire-folder removal. Unfinished processing must first be canceled; unavailable Recycle Bin or unsafe folder ownership refuses the operation. Successful deletion moves the folder to Windows Recycle Bin for recovery.

**Ctrl+Shift+F9** toggles Start/Stop by default while MeetTape runs, including when hidden in the tray. Change **Recording hotkey** in Settings → Recording and Save to apply and retain another combination without restarting. An occupied shortcut leaves the previous binding available. Finish Name / Trim after Stop before starting again. Windows notifications confirm actual recording transitions without focusing the window; status remains available in the window/tray if notifications are suppressed. If the shortcut is occupied at startup, use the buttons or tray.

**Settings → General** contains an application allowlist for microphone-based notifications. Enter Windows process names separated by commas (e.g. `ms-teams.exe, Zoom.exe, chrome.exe`). An empty list disables both microphone-based notifications, including after upgrading. Enable **Offer recording when an allowed app uses the microphone** to suggest starting recording, and/or **Offer to stop recording when allowed apps release the microphone** to suggest stopping after the configured delay (30 seconds by default). Both options are off by default. A browser process can represent multiple tabs; MeetTape cannot distinguish calls from other microphone use within that process. Microphone activity is not proof of a meeting: muted/listen-only meetings may not be detected.

**Settings → Recording** allows an independent reminder after both audio tracks have been quiet for the configured duration (enabled by default, five minutes, −40 dBFS per track). Adjust the Me and Them thresholds separately to account for background noise. Stop reminders offer **Stop recording** and **Keep recording**; recording never stops automatically. Notifications work in the tray. **Settings → Processing** also provides a separate trim silence threshold (−45 dBFS by default). Raising a threshold towards zero treats louder audio as silence. Always review the suggested trim interval before accepting; original recordings are retained.

**Settings → Reminders** lets you add local meeting reminders with an optional name, date/time for one-time alerts, or time and selected weekdays for recurring alerts. Notifications appear one minute before the meeting, with **Start recording** and **Remind in 5 min**; dismissing an alert leaves future repeats enabled. Start recording never stops an active capture. Save settings to apply edits. In an installed build, you can enable **Run MeetTape when Windows starts (in the tray)** in **Settings → General**. MeetTape must remain running (the window may be hidden in the tray); **Exit** stops reminders.

Shipped UI text and prompt instructions are in English. The editable transcription prompt targets Russian (`ru`) while preserving the original spoken words, including repetitions and self-corrections; the default Summary requests Russian output. Updates preserve existing custom prompts and documents. To adopt the latest [built-in transcription prompt](prompts/transcription.md) in an existing installation, copy its text into **Settings → API & prompts → Transcription** and Save; this is optional and never automatic. Cloud transcription uploads audio to your configured API; Local transcription processes audio on this PC without uploading it. Summary, if enabled, still uploads the completed transcript to its separately configured API. Pending/retried jobs and Resume use current selected settings, while already running jobs retain their initial settings. Checkpoints from another model or provider are archived and reprocessed; completed documents are not replaced automatically. Automatic GitHub update checks do not block recording.

**OpenAI transcription fallback:** In **Settings → API & prompts → Transcription**, select model `whisper-1`, `gpt-4o-transcribe-diarize` or `gpt-transcribe`, set endpoint `https://api.openai.com/v1/audio/transcriptions`, and configure an environment variable holding your OpenAI API key. These models upload MP3 via multipart Audio Transcriptions API; existing Chat Completions remains available for other models. `whisper-1` (`verbose_json` with segment timestamps) and `gpt-4o-transcribe-diarize` provide segment start times; the plain-text `gpt-transcribe` response can only be placed at the beginning of each prepared audio chunk (approximately, not at the actual start of each utterance). The saved transcription prompt remains required by the current session configuration but is not sent to these native models. Changing a model for unfinished sessions archives incompatible saved chunk checkpoints and reprocesses their audio; completed transcripts are not automatically overwritten. The separate Summary endpoint, model and settings do not change. OpenAI has announced retirement of `whisper-1` and the diarization model on February 26, 2027.

**Local offline transcription:** In the same Transcription tab, select **Local optimized (batch WAV)** (recommended), **Local legacy (MP3 chunks)** or **Cloud API (Gemini / OpenAI)**. Both local modes use a compatible `.gguf` file selected with **Browse**, or **Download Parakeet Ultra (525 MiB)**. The verified model is stored in `%LOCALAPPDATA%\MeetTape\Models` and survives updates. The Windows installer bundles the CPU transcribe.cpp CLI and FFmpeg, so local speech processing needs no cloud API key, Python, network access or other installed application. **Local optimized** prepares separate 16 kHz WAV segments of approximately three minutes for Me and Them directly from the selected audio, then processes all outstanding segments with one model load via the native batch CLI. Every successful segment is checkpointed immediately. The earlier **Local legacy** retains the per-MP3-chunk pipeline for comparison and recovery. Cloud API retains the existing Gemini/OpenAI protocol, MP3 preparation and prompt; all connection settings are preserved when switching. Optimized local WAVs/checkpoints are stored separately from existing Cloud/legacy files; changing a model within a mode can archive incompatible results. Completed transcripts are never overwritten automatically. Native model timestamps remain estimates, and optional Summary still uses its own configured API. There is no automatic paid fallback. Windows x64 CPU must support AVX2 for the bundled native engine.

## Installation

Download **OriApps.MeetTape-win-Setup.exe** from [GitHub Releases](https://github.com/Akilaydin/OriApps.MeetTape/releases) and run it. Velopack installs for the current user without administrator rights, creates a Start menu shortcut and registers MeetTape in Windows Installed apps. FFmpeg 9.0 and the CPU local ASR engine with their licenses are bundled; speech model weights are downloaded separately by explicit user action.

For updates, stop recording and finish naming the meeting. MeetTape checks for updates automatically at launch and every five minutes; a temporary check failure retains the last discovered update. Open **Settings → About**, then choose **Update** when a newer version is available and explicitly confirm **Download and restart**. Checking never downloads; save or discard Settings edits before updating. Declining or closing the dialog keeps the current version. Downloads never install automatically on the next launch. MeetTape joins preparation/processing and saves checkpoints before restarting. Use Exit in other MeetTape windows/trays first. Updates require an installed build; source/portable builds display instructions instead.

To uninstall, use **Exit** in every MeetTape window/tray, then remove **MeetTape** from Windows **Settings → Apps → Installed apps**. User settings/prompts (`%APPDATA%\MeetTape`), recordings/checkpoints (default `%LOCALAPPDATA%\MeetTape\Meetings`) and named User environment API keys remain. Keep prompt and meeting paths outside `%LOCALAPPDATA%\OriApps.MeetTape`; its `current` directory is replaced by updates and its installation root is removed on uninstall.

## Output

Persistent diagnostics are stored in `%LOCALAPPDATA%\MeetTape\Logs\meettape.log`, with up to five files of 1 MiB each (`.1`–`.4` are older logs). Logs contain technical errors and workflow stages, survive restarts, and redact API keys and URL credentials. Use **Open logs folder** in Settings to open Windows Explorer; a missing folder is created without changing settings or log files. Logging failure never blocks recording. The UI shows the cause and available recovery action.

Final folders use `Weekly sync_13.10.2026 10-30 01h25m`: title, local start time and audio duration in whole hours/minutes. Empty titles use `Unnamed meeting`; occupied destinations are preserved and the next available numeric suffix (` (2)`, ` (3)`, ...) is appended automatically. The session UUID stays in `session.json`.

```text
<session-folder>/
  me.mp3             # Original microphone audio
  them.mp3           # Original system audio
  transcription.md   # Complete transcript
  summary.md         # Optional Summary
  session.json       # Saved state and progress
```

## Documentation

- [LICENSE](LICENSE) — GPL-3.0-only for MeetTape; [third-party notices](THIRD-PARTY-NOTICES.txt) are included in releases and installations.
- [PRODUCT.md](PRODUCT.md) — user behavior.
- [ARCHITECTURE.md](ARCHITECTURE.md) — implementation.
- [AGENTS.md](AGENTS.md) — coding rules.

## Prerequisites

- Windows x64; FFmpeg 9.0 is included in Setup and update packages.
- For transcription: a compatible local GGUF speech model and AVX2-capable CPU for offline ASR, or a Chat Completions API/model supporting MP3 `input_audio` or the OpenAI Audio Transcriptions API with `whisper-1`, `gpt-transcribe`, or `gpt-4o-transcribe-diarize`. Configure credentials only for enabled API stages.
- .NET 10 SDK for source builds; the installer includes the application runtime.

## Packaging from source

Install the build-only tool with `dotnet tool install vpk --version 1.2.161 --tool-path dist/vpk`, then run `./tools/Packaging/Build-Package.ps1 -Version <major.minor.patch> -VpkPath ./dist/vpk/vpk.exe` in PowerShell 7. It publishes win-x64, verifies the pinned FFmpeg archive SHA-256 and generates Setup, a full package and `releases.win.json` under `dist/releases`. Full packages provide the supported update fallback; delta generation is disabled. Software/headless tests and two-version package/install/uninstall smoke run on disposable GitHub CI runners. Production publication runs only after a reviewed PR promotes `main` to `release`.
