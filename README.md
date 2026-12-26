# Video Editor

Offline Windows app for short videos and reels:

- **Subtitles from speech** (Whisper): English and about 100 other languages, with auto-detect. Edit them in a list, see them live on the video, save as `.srt` / `.vtt` / `.ass` / `.txt`, or burn them into the video. Reel captions (2-4 words at a time) with the word lighting up as it is spoken.
- **Subtitles in another language**: same as the speech, English, Roman Urdu ("aap kaise hain"), Urdu, Arabic, Hindi and 40+ more, with an offline translator (M2M100). Urdu and Arabic are burned right-to-left with a font that has the letters.
- **Extract audio**: original sound, voice only, music only, or your new mix, as MP3 / M4A / WAV / FLAC / Opus.
- **Make background music quieter or remove it** (Demucs). Separate once, then move the Voice and Music sliders and hear the result live in the player before exporting.
- **GPU or CPU**, chosen in Settings: NVIDIA CUDA, DirectML (AMD, Intel, older NVIDIA, any DirectX 12 GPU) or CPU. GPU detection, a benchmark, and automatic CPU fallback if the GPU fails.
- **Voice effects**: clean up the voice, filters (deep, man, woman, child, robot, radio and more), moods, and an offline AI voice changer with 26 voices.
- Hardware video encoders for export (NVIDIA NVENC, AMD AMF, Intel Quick Sync, or x264), tested on your PC.

**Download:** [VideoEditor.exe from the latest release](https://github.com/ikramarshad/video_editor/releases/latest) (Windows 10/11, 64-bit, single file).

Version 1.3.2 check:
- SHA-256: `f7918cd8182ad9bf7261cc85b816270981546336ff32c47c13dc16fd2bd04e06`
- [VirusTotal report](https://www.virustotal.com/gui/file/f7918cd8182ad9bf7261cc85b816270981546336ff32c47c13dc16fd2bd04e06/detection): 1 of 69 engines flags it. That one is Bkav Pro with a generic name ("W32.Malware.612EDA15"). The other 68 find nothing. It is believed to be a false positive, common for new, unsigned single-file .NET apps. The code is all here to read or build yourself.

![Player with reel captions and boxed captions](docs/player-preview.png)

## Requirements

- Windows 10 or 11, 64-bit.
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) for the video preview (already on Windows 11 and most Windows 10 PCs). Without it everything except the preview still works.
- Disk: about 1.3 GB (CPU) / 1.7 GB (DirectML) / 5 GB (NVIDIA CUDA) for the AI engine, plus the models you pick: the ones your settings use are about 4 GB, all models together about 17 GB. Any drive works, not only C:.
- Internet only for the downloads. Download the models up front (setup or Tools > AI models) and it runs with no internet at all.
- The exe is not code-signed yet, so Windows SmartScreen may say "Windows protected your PC": click *More info > Run anyway*.

## Use it

1. Download `VideoEditor.exe` from [Releases](https://github.com/ikramarshad/video_editor/releases/latest) and run it (single file, no install).
2. First start: the setup window asks **where to keep the big files** (it shows the free space on each drive and suggests the one with the most room), downloads **FFmpeg**, installs the **AI engine** (it detects your GPU and picks CUDA, DirectML or CPU) and, if you want, downloads **the models your settings use, or all of them**. No admin rights needed. You can move everything to another drive later in Settings > Storage.
3. Drop a video on the player.
4. **Subtitles** tab: choose *Speech* (or Auto detect) and *Subtitles in*, then *Generate subtitles*. Pick a style (Reel bold, Yellow karaoke, Boxed, Classic, Minimal top) or *Edit style...*. Double-click a line to edit. *Burn into video* when done.
5. **Music & audio** tab: *Separate voice and music*, then *Remove music* / *Quieter music* or the sliders, tick *Hear the new mix*, then *Export video with this audio*. *Extract audio* saves sound files.
6. **Tools > GPU and speed test** measures CPU, CUDA, DirectML and the video encoders, and can set the fastest device.

Exports are saved next to the original video unless an output folder is set in Settings. Running work shows in the **Jobs** tab and can be cancelled.

While a job runs, the player shows a progress card with the percentage, time left and a Cancel button (Hide keeps working in the background; progress also shows in the status bar and on the taskbar button). The window size, panel width, style and every setting are remembered.

Shortcuts: Space play/pause, Left/Right seek, Ctrl+N add, Ctrl+K split, Ctrl+M merge, Ctrl+[ / Ctrl+] set start/end from the player, Ctrl+Z/Y undo/redo, Ctrl+E export, Ctrl+B benchmark (F1 shows all).

## Voice effects

Music & audio > Voice effects:

- **Clean up the voice**: less noise and hum, clearer words, even loudness.
- **Filters** (FFmpeg, fast): deep voice, man, woman, child / baby, chipmunk, monster, robot, old radio, phone call, echo, custom pitch. They move the pitch and tone of the same voice.
- **AI voice** (OpenVoice V2, offline, about 125 MB once): the speech becomes a natural different voice (3 women, 3 men), or a voice copied from your own 10-60 s recording. Needs the voice/music separation first; on a normal CPU it takes about as long as the video, then it is saved.
- **Mood**: happy, excited, sad, angry, scared, calm, whisper. These change tone and energy, not how the words were spoken.
- **Listen** plays 12 s from the play position with the effect. Export video and Extract audio use the effect.

Only use a voice you have the right to use: your own, or a person who gave you permission. Every speaker in the video gets the new voice; it sounds best with one speaker.

## Versions

The version is in the title bar. Help > What's new lists the changes (CHANGELOG.md); it opens once after an update.

## How it is built

| Part | What |
|---|---|
| `app/` | C# .NET 8 WinForms app. The player is an HTML page (`app/web/player.html`) in WebView2, so captions are previewed with the same style as the export. |
| `engine/ve_engine.py` | Python AI engine (faster-whisper + Demucs + PyTorch). The app runs it in the background and reads JSON progress lines. It is built into the exe and copied next to the engine's Python. |
| FFmpeg | Downloaded on first start (Gyan.dev "essentials" 8.0 build from GitHub, checksum verified). Reads every format, extracts audio, mixes, burns subtitles (libass), encodes (x264, NVENC, AMF, Quick Sync). |
| Translator | M2M100 418M or 1.2B (Meta, MIT) through Hugging Face Transformers. Roman Urdu: Whisper writes Urdu/Hindi speech in Devanagari (which has the vowels), then a built-in transliterator turns it into Roman letters. |

All engine packages are pinned with hashes in `engine/requirements-lock.txt` (PyTorch 2.4.1 is installed first from the CUDA 12.1, DirectML or CPU index). The engine installs into a new folder and only replaces the old one after an import test passes.

Long videos are separated in 5-minute pieces, so memory use stays flat (about 1-2 GB) even for an hour of audio.

Old GPUs: DirectML cannot do the complex-number FFTs inside Demucs, so the engine runs those small steps on the CPU and the neural network on the GPU (`patch_demucs_spectral_on_cpu`). Whisper uses CUDA on NVIDIA and fast int8 on the CPU elsewhere.

### Build

On Windows: `dotnet publish app -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true`

On Linux: `tools/build-windows.sh` (adds a stub WindowsDesktop SDK so the Windows app compiles on Linux). Output: `dist/VideoEditor.exe`.

### Tests

- `cd tests/LogicTests && dotnet run -- some-video.mp4`: subtitle formats, wrapping, reel captions, and the full pipeline (Whisper, Demucs, audio export, burned export) on any OS. Needs `ffmpeg` and `VE_ENGINE_PYTHON` set to a Python with the engine packages.
- `python -m pytest engine/tests`: engine checks without model downloads.

## Privacy

No account, no telemetry, nothing is uploaded. Videos are processed on your PC. Settings and logs live in `%LOCALAPPDATA%\VideoEditor`; the engine, models, FFmpeg and cache live in the folder chosen in setup (Settings > Storage shows it). Logs contain file paths; delete the folder to remove everything.

## Licenses

This app's own code: [MIT](LICENSE).

Third-party parts: see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Whisper, faster-whisper, Demucs, M2M100, PyTorch and torch-directml are permissive (MIT/BSD) and allow commercial use. FFmpeg (GPL) is a separate program that the app downloads on the user's PC; it is not inside the exe.
