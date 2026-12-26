# Third-party software

The exe itself contains only this app and Microsoft .NET / WebView2 SDK code. The AI engine and FFmpeg are downloaded on the user's PC by the setup window.

| Component | Used for | License | Commercial use |
|---|---|---|---|
| OpenAI Whisper models (via Systran faster-whisper conversions) | speech to text | MIT | yes |
| faster-whisper, CTranslate2 | running Whisper | MIT | yes |
| Demucs (code and pretrained models), Meta | voice / music separation | MIT | yes |
| PyTorch | AI runtime | BSD-3-Clause | yes |
| torch-directml, Microsoft | GPU through DirectML | MIT | yes |
| NVIDIA CUDA / cuDNN libraries (inside the PyTorch CUDA build) | NVIDIA GPU | NVIDIA redistributable license | yes, as part of PyTorch |
| M2M100 418M / 1.2B (Meta) via Hugging Face Transformers | offline translation of subtitles | MIT (model), Apache-2.0 (Transformers) | yes |
| OpenVoice V2 tone colour converter (MyShell, MIT), code adapted in engine/ve_voice.py, weights downloaded from Hugging Face myshell-ai/OpenVoiceV2 | AI voice changer | MIT (code and weights) | yes |
| Kokoro-82M voices (hexgrad), run with kokoro-onnx | the 26 built-in voice samples in engine/voices/ were made with it (the two child voices were then pitch-shifted with rubberband; Kokoro itself is not shipped) | Apache-2.0 | yes |
| soundfile / libsndfile | WAV reading/writing | BSD-3 / LGPL-2.1 | yes |
| Python, uv | engine runtime and installer | PSF / MIT or Apache-2.0 | yes |
| Microsoft .NET 8, WebView2 SDK | app runtime, preview | MIT / BSD-style Microsoft license | yes |
| FFmpeg 8.0 (Gyan.dev "essentials" Windows build) | video and audio processing | GPL-3.0 (includes x264, x265) | see below |
| Noto / Segoe UI fonts | Urdu and Arabic subtitles | fonts on the user's PC, not shipped | - |

Not used on purpose: NLLB-200 (translation) is CC-BY-NC, non-commercial only.

## What the FFmpeg GPL build means for this app

- The app never contains FFmpeg. It runs `ffmpeg.exe` as a separate program, which the setup window downloads from the Gyan.dev release on GitHub onto the user's PC (with its LICENSE file).
- Running a GPL program as a separate process does not make this app GPL. The app can have any license, open or closed, and can be sold.
- If a future release *bundles* ffmpeg.exe in the download (for an offline installer), that is still allowed, but then the release must include FFmpeg's license text and a link to the matching source code (https://github.com/GyanD/codexffmpeg and https://ffmpeg.org).
- If a GPL-free stack is ever needed, an LGPL FFmpeg build works too, but loses the x264 CPU encoder (the NVENC / AMF / Quick Sync GPU encoders stay).
- Licenses were checked on 2026-12-25. Check again before a commercial release.
