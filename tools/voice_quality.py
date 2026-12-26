"""Checks every built-in AI voice: word errors (Whisper) and pitch after conversion.

Usage: python tools/voice_quality.py speech.wav --model-dir MODELS [--whisper base.en] [--max-wer 15]
speech.wav: clear speech (one or more speakers). Fails (exit 1) when a voice has more word errors than --max-wer %.
"""
import argparse, glob, os, re, subprocess, sys, tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
ENGINE = os.path.join(HERE, "..", "engine", "ve_engine.py")
VOICES = os.path.join(HERE, "..", "engine", "voices")
sys.path.insert(0, os.path.dirname(ENGINE))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("speech")
    ap.add_argument("--model-dir", required=True)
    ap.add_argument("--whisper", default="base.en")
    ap.add_argument("--max-wer", type=float, default=15)
    ap.add_argument("--voices", default="")
    a = ap.parse_args()
    import numpy as np, soundfile as sf
    import ve_engine
    from faster_whisper import WhisperModel
    snap = glob.glob(os.path.join(a.model_dir, f"models--Systran--faster-whisper-{a.whisper}", "snapshots", "*"))
    wm = WhisperModel(snap[0] if snap else a.whisper, device="cpu", compute_type="int8")

    def words(path):
        segs, _ = wm.transcribe(path, language="en", beam_size=5)
        return re.findall(r"[a-z']+", " ".join(s.text for s in segs).lower())

    def wer(r, h):
        d = list(range(len(h) + 1))
        for i in range(1, len(r) + 1):
            prev, d[0] = d[0], i
            for j in range(1, len(h) + 1):
                cur = min(d[j] + 1, d[j - 1] + 1, prev + (r[i - 1] != h[j - 1]))
                prev, d[j] = d[j], cur
        return 100.0 * d[len(h)] / max(1, len(r))

    tmp = tempfile.mkdtemp()
    src = os.path.join(tmp, "src22.wav")
    subprocess.run(["ffmpeg", "-loglevel", "error", "-y", "-i", a.speech, "-ac", "1", "-ar", "22050", src], check=True)
    ref_words = words(src)
    ids = a.voices.split(",") if a.voices else sorted(f[:-5] for f in os.listdir(VOICES) if f.endswith(".flac"))
    bad = []
    for vid in ids:
        out = os.path.join(tmp, vid + ".wav")
        subprocess.run([sys.executable, "-I", ENGINE, "voice-convert", "--input", src, "--reference", os.path.join(VOICES, vid + ".flac"),
                        "--out", out, "--model-dir", a.model_dir, "--offline"], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        x, sr = sf.read(out, dtype="float32")
        r, rsr = sf.read(os.path.join(VOICES, vid + ".flac"), dtype="float32")
        w = wer(ref_words, words(out))
        print(f"{vid:14s} word errors {w:5.1f}%   pitch {ve_engine.median_pitch(x, sr):5.0f} Hz (voice sample {ve_engine.median_pitch(r, rsr):5.0f} Hz)", flush=True)
        if w > a.max_wer:
            bad.append(vid)
    print("ALL OK" if not bad else "TOO MANY WORD ERRORS: " + ", ".join(bad))
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
