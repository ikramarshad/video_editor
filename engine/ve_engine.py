#!/usr/bin/env python3
"""Video Editor AI engine.

A small command line program that the Windows app runs in the background.
It does the heavy AI work and talks to the app with one JSON object per line
on stdout:

    {"type": "progress", "pct": 42.0, "msg": "Transcribing 0:31 / 1:14"}
    {"type": "log", "msg": "..."}
    {"type": "result", ...}
    {"type": "error", "msg": "...", "detail": "..."}

Commands
    detect      what hardware and AI backends this machine has
    benchmark   speed test of CPU / CUDA / DirectML (+ real model tests)
    transcribe  speech to subtitles with Whisper (faster-whisper)
    separate    split voice and background music with Demucs
    models      list downloaded models
    download    download a model ahead of time

Audio is passed in as WAV files that the app already made with FFmpeg.
"""
from __future__ import annotations

import argparse
import json
import math
import os
import platform
import sys
import time
import traceback
import warnings
from pathlib import Path

warnings.filterwarnings("ignore", message=".*pkg_resources is deprecated.*")
warnings.filterwarnings("ignore", category=UserWarning, module="torch.functional")
warnings.filterwarnings("ignore", message=".*weight_norm.*is deprecated.*")

ENGINE_VERSION = "1.0.0"

if sys.platform == "win32":
    # faster-whisper (CTranslate2) needs cuBLAS and cuDNN for the GPU. The CUDA build of
    # PyTorch already ships them, so let Windows find them there.
    try:
        import importlib.util as _ilu
        _spec = _ilu.find_spec("torch")
        if _spec and _spec.origin:
            _lib = os.path.join(os.path.dirname(_spec.origin), "lib")
            if os.path.isdir(_lib):
                os.add_dll_directory(_lib)
                os.environ["PATH"] = _lib + os.pathsep + os.environ.get("PATH", "")
    except Exception:
        pass

def _pkg_resources_shim():
    """ctranslate2 4.5 does 'import pkg_resources' on Windows only to find its own folder.
    New setuptools versions no longer ship pkg_resources, so give it a tiny stand-in."""
    try:
        import pkg_resources  # noqa: F401
        return
    except Exception:
        pass
    import importlib.util
    import types
    mod = types.ModuleType("pkg_resources")

    def resource_filename(package, resource=""):
        spec = importlib.util.find_spec(package)
        base = list(spec.submodule_search_locations)[0] if spec and spec.submodule_search_locations else os.path.dirname(spec.origin)
        return os.path.join(base, resource) if resource else base
    mod.resource_filename = resource_filename
    sys.modules["pkg_resources"] = mod


_pkg_resources_shim()

WHISPER_MODELS = {
    # name shown in the app -> faster-whisper model id
    "tiny": "tiny",
    "base": "base",
    "small": "small",
    "medium": "medium",
    "tiny.en": "tiny.en",
    "base.en": "base.en",
    "small.en": "small.en",
    "medium.en": "medium.en",
    "large-v3-turbo": "large-v3-turbo",
    "large-v3": "large-v3",
    "distil-large-v3": "distil-large-v3",
}
DEMUCS_MODELS = ["htdemucs", "htdemucs_ft", "mdx_extra"]


# --------------------------------------------------------------------------
# model store: what is downloaded, complete downloads, offline loading
# --------------------------------------------------------------------------

WHISPER_REPOS = {
    "tiny": "Systran/faster-whisper-tiny", "tiny.en": "Systran/faster-whisper-tiny.en",
    "base": "Systran/faster-whisper-base", "base.en": "Systran/faster-whisper-base.en",
    "small": "Systran/faster-whisper-small", "small.en": "Systran/faster-whisper-small.en",
    "medium": "Systran/faster-whisper-medium", "medium.en": "Systran/faster-whisper-medium.en",
    "large-v3": "Systran/faster-whisper-large-v3",
    "large-v3-turbo": "mobiuslabsgmbh/faster-whisper-large-v3-turbo",
    "distil-large-v3": "Systran/faster-distil-whisper-large-v3",
}
WHISPER_PATTERNS = ["config.json", "preprocessor_config.json", "model.bin", "tokenizer.json", "vocabulary.*"]
TRANSLATION_FILES = ["config.json", "generation_config.json", "pytorch_model.bin", "sentencepiece.bpe.model",
                     "special_tokens_map.json", "tokenizer_config.json", "vocab.json"]
DEMUCS_SIGS = {
    "htdemucs": ["955717e8"],
    "htdemucs_ft": ["f7e0c4bc", "d12395a8", "92cfc3b6", "04573f0d"],
    "mdx_extra": ["e51eebcc", "a1d90b5c", "5d2d6c55", "cfa93e08"],
}
# kind, name, size in MB (download size), what it is for
MODEL_CATALOG = [
    ("whisper", "tiny.en", 74, "English subtitles, fastest"),
    ("whisper", "base.en", 141, "English subtitles, fast"),
    ("whisper", "small.en", 464, "English subtitles, good (default)"),
    ("whisper", "medium.en", 1460, "English subtitles, most accurate"),
    ("whisper", "tiny", 75, "Any language, fastest, rough"),
    ("whisper", "base", 141, "Any language, fast, rough"),
    ("whisper", "small", 464, "Any language, good"),
    ("whisper", "medium", 1460, "Any language, better"),
    ("whisper", "large-v3-turbo", 1547, "Any language, best balance (default for other languages)"),
    ("whisper", "large-v3", 2948, "Any language, most accurate, slow"),
    ("whisper", "distil-large-v3", 1446, "English, large quality at medium speed"),
    ("translation", "m2m100_418M", 1850, "Translator, fast (default)"),
    ("translation", "m2m100_1.2B", 4735, "Translator, better quality"),
    ("demucs", "htdemucs", 80, "Voice / music split, good and fast (default)"),
    ("demucs", "htdemucs_ft", 321, "Voice / music split, cleaner voice, slower"),
    ("demucs", "mdx_extra", 638, "Voice / music split, older model"),
    ("voice", "openvoice_v2", 125, "AI voice changer (natural voices)"),
]


class ModelMissing(RuntimeError):
    pass


def _hf_home(model_dir):
    return os.environ.get("HF_HOME") or model_dir or os.path.join(Path.home(), ".cache", "huggingface")


def _torch_home(model_dir):
    return os.environ.get("TORCH_HOME") or model_dir or os.path.join(Path.home(), ".cache", "torch")


def _repo_for(kind, name, model_dir):
    """(repo id, HF cache folder, file patterns) for a model."""
    if kind == "whisper":
        return WHISPER_REPOS.get(name, name), (model_dir or os.path.join(_hf_home(model_dir), "hub")), WHISPER_PATTERNS
    if kind == "translation":
        return TRANSLATION_MODELS.get(name, name), (model_dir or os.path.join(_hf_home(model_dir), "hub")), TRANSLATION_FILES
    if kind == "voice":
        return "myshell-ai/OpenVoiceV2", (model_dir or os.path.join(_hf_home(model_dir), "hub")), ["converter/checkpoint.pth", "converter/config.json"]
    if kind == "demucs":
        hf_name = "HTDemucs" if name == "htdemucs" else ("HTDemucs-" + name[9:] if name.startswith("htdemucs_") else "Demucs-" + name)
        files = [f"{name}.yaml"] + [f"{sig}.safetensors" for sig in DEMUCS_SIGS.get(name, [])]
        return "adefossez/" + hf_name, os.path.join(_hf_home(model_dir), "hub"), files
    raise ValueError(f"unknown model kind {kind}")


def _complete_snapshot(kind, name, model_dir):
    """Folder of a fully downloaded copy of the model, or None."""
    repo, cache, files = _repo_for(kind, name, model_dir)
    snaps = Path(cache) / ("models--" + repo.replace("/", "--")) / "snapshots"
    if not snaps.is_dir():
        return None
    for snap in sorted(snaps.iterdir(), key=lambda x: x.stat().st_mtime, reverse=True):
        def has(pattern):
            if "*" in pattern:
                return any(f.is_file() and f.stat().st_size > 0 for f in snap.glob(pattern))
            f = snap / pattern
            return f.is_file() and f.stat().st_size > 0
        if kind == "whisper":
            need = ["config.json", "model.bin", "tokenizer.json", "vocabulary.*"]
        else:
            need = files
        if all(has(n) for n in need):
            return snap
    return None


def _legacy_demucs(name, model_dir):
    ck = Path(_torch_home(model_dir)) / "hub" / "checkpoints"
    sigs = DEMUCS_SIGS.get(name, [])
    found = [next(iter(ck.glob(f"{sig}-*.th")), None) for sig in sigs] if ck.is_dir() else []
    return found if sigs and found and all(f is not None and f.stat().st_size > 0 for f in found) else None


def model_status(kind, name, model_dir):
    repo, cache, _ = _repo_for(kind, name, model_dir)
    repo_dir = Path(cache) / ("models--" + repo.replace("/", "--"))
    paths = [str(repo_dir)] if repo_dir.exists() else []
    installed = _complete_snapshot(kind, name, model_dir) is not None
    if kind == "demucs":
        legacy = _legacy_demucs(name, model_dir)
        if legacy:
            installed = True
            paths += [str(f) for f in legacy]
    size = 0
    for p in paths:
        p = Path(p)
        if p.is_file():
            size += p.stat().st_size
        elif p.is_dir():
            size += sum(f.stat().st_size for f in p.rglob("*") if f.is_file() and not f.is_symlink())
    partial = not installed and size > 0
    return {"installed": installed, "partial": partial, "paths": paths, "size_on_disk_mb": round(size / 2 ** 20)}


def _dir_bytes(path):
    total = 0
    for root, _dirs, files in os.walk(path):
        for f in files:
            try:
                fp = os.path.join(root, f)
                if not os.path.islink(fp):
                    total += os.path.getsize(fp)
            except OSError:
                pass
    return total


def download_model(kind, name, model_dir, attempts=4):
    """Download every file of a model (resumes half-finished files), check it is complete."""
    import threading
    from huggingface_hub import snapshot_download
    if _complete_snapshot(kind, name, model_dir) is not None:
        return
    if os.name == "nt":
        # Windows without Developer Mode cannot make symlinks ([WinError 1314]); store real files instead
        import huggingface_hub.file_download as _fd
        _fd.are_symlinks_supported = lambda *args, **kwargs: False
    repo, cache, patterns = _repo_for(kind, name, model_dir)
    expected = next((mb for k, n, mb, _ in MODEL_CATALOG if k == kind and n == name), 0) * 2 ** 20
    repo_dir = os.path.join(cache, "models--" + repo.replace("/", "--"))
    start = _dir_bytes(repo_dir) if os.path.isdir(repo_dir) else 0
    stop = threading.Event()

    def watch():
        while not stop.wait(1.0):
            got = (_dir_bytes(repo_dir) if os.path.isdir(repo_dir) else 0)
            if expected:
                progress(min(99, 100.0 * got / expected),
                         f"Downloading {name}: {got / 2 ** 20:.0f} of {expected / 2 ** 20:.0f} MB")
            else:
                progress(50, f"Downloading {name}: {got / 2 ** 20:.0f} MB")
    t = threading.Thread(target=watch, daemon=True)
    t.start()
    last = None
    try:
        for i in range(attempts):
            try:
                snapshot_download(repo, cache_dir=cache, allow_patterns=patterns)
                if _complete_snapshot(kind, name, model_dir) is not None:
                    return
                last = RuntimeError("some files are missing after the download")
            except Exception as exc:  # network drop: try again, finished files are kept
                last = exc
            if i + 1 < attempts:
                log(f"Download of {name} was interrupted ({last}); trying again ({i + 2}/{attempts})")
                time.sleep((2, 5, 15, 30)[min(i, 3)])
    finally:
        stop.set()
    raise RuntimeError(f"Could not download the model '{name}'. Check the internet connection and try again. ({last})")


def ensure_model(kind, name, model_dir, offline=False):
    """Path of a complete local copy, downloading it first if allowed. Never touches the
    network when the model is already complete."""
    snap = _complete_snapshot(kind, name, model_dir)
    if snap is None and kind == "demucs" and _legacy_demucs(name, model_dir):
        return None  # old-style download, loaded by demucs itself from its folder
    if snap is None:
        if offline or os.environ.get("VE_OFFLINE") == "1":
            raise ModelMissing(f"The model '{name}' is not downloaded yet. Open Tools > AI models and download it "
                               f"(or allow downloads in Settings).")
        download_model(kind, name, model_dir)
        snap = _complete_snapshot(kind, name, model_dir)
    return snap


def load_demucs(name, model_dir, offline=False):
    from demucs.apply import BagOfModels
    if name not in DEMUCS_SIGS:  # test models and names this app does not list: demucs' own loader
        from demucs.pretrained import get_model
        return get_model(name)
    snap = ensure_model("demucs", name, model_dir, offline)
    if snap is not None:
        import yaml
        from demucs.hf import load_safetensors_model
        with open(snap / f"{name}.yaml") as fh:
            bag = yaml.safe_load(fh)
        models = [load_safetensors_model(snap / f"{sig}.safetensors") for sig in bag["models"]]
        return BagOfModels(models, bag.get("weights"), bag.get("segment"))
    # files downloaded by an older version (torch hub checkpoints): load them without the network
    from demucs.pretrained import REMOTE_ROOT, _parse_remote_files
    from demucs.repo import AnyModelRepo, BagOnlyRepo, RemoteRepo
    model_repo = RemoteRepo(_parse_remote_files(REMOTE_ROOT / "files.txt"))
    return AnyModelRepo(model_repo, BagOnlyRepo(REMOTE_ROOT, model_repo)).get_model(name)


# --------------------------------------------------------------------------
# output helpers
# --------------------------------------------------------------------------

_stdout = sys.stdout


def emit(kind: str, **data) -> None:
    data["type"] = kind
    _stdout.write(json.dumps(data, ensure_ascii=False) + "\n")
    _stdout.flush()


def progress(pct: float, msg: str = "") -> None:
    emit("progress", pct=round(max(0.0, min(100.0, pct)), 1), msg=msg)


def log(msg: str) -> None:
    emit("log", msg=msg)


def fmt_time(sec: float) -> str:
    sec = max(0, int(sec))
    h, rem = divmod(sec, 3600)
    m, s = divmod(rem, 60)
    return f"{h}:{m:02d}:{s:02d}" if h else f"{m}:{s:02d}"


class _StdoutToLog:
    """Libraries sometimes print to stdout; keep our JSON stream clean."""

    def write(self, text):
        text = text.strip()
        if text:
            log(text)

    def flush(self):
        pass


# --------------------------------------------------------------------------
# devices
# --------------------------------------------------------------------------

def _try_import_torch():
    try:
        import torch  # noqa
        return torch
    except Exception:
        return None


def _try_import_dml():
    try:
        import torch_directml  # noqa
        return torch_directml
    except Exception:
        return None


def detect_info() -> dict:
    info = {
        "engine_version": ENGINE_VERSION,
        "python": platform.python_version(),
        "os": platform.platform(),
        "cpu": {
            "name": _cpu_name(),
            "threads": os.cpu_count() or 1,
        },
        "torch": None,
        "cuda": {"available": False, "devices": []},
        "directml": {"available": False, "devices": []},
        "whisper_cuda": False,
        "recommended": {"separate": "cpu", "transcribe": "cpu"},
        "notes": [],
    }
    torch = _try_import_torch()
    if torch is None:
        info["notes"].append("PyTorch is not installed in the engine.")
    else:
        info["torch"] = torch.__version__
        try:
            if torch.cuda.is_available():
                info["cuda"]["available"] = True
                info["cuda"]["version"] = torch.version.cuda
                for i in range(torch.cuda.device_count()):
                    p = torch.cuda.get_device_properties(i)
                    info["cuda"]["devices"].append({
                        "index": i,
                        "name": p.name,
                        "memory_gb": round(p.total_memory / 1024 ** 3, 1),
                        "compute_capability": f"{p.major}.{p.minor}",
                    })
        except Exception as exc:  # broken driver etc.
            info["notes"].append(f"CUDA check failed: {exc}")
    dml = _try_import_dml()
    if dml is not None:
        try:
            n = dml.device_count()
            info["directml"]["available"] = n > 0
            for i in range(n):
                info["directml"]["devices"].append({"index": i, "name": dml.device_name(i)})
        except Exception as exc:
            info["notes"].append(f"DirectML check failed: {exc}")
    try:
        import ctranslate2
        info["whisper_cuda"] = ctranslate2.get_cuda_device_count() > 0
        info["ctranslate2"] = ctranslate2.__version__
    except Exception:
        pass

    if info["cuda"]["available"]:
        info["recommended"]["separate"] = "cuda"
    elif info["directml"]["available"]:
        info["recommended"]["separate"] = "directml"
    if info["whisper_cuda"]:
        info["recommended"]["transcribe"] = "cuda"
    elif info["directml"]["available"]:
        info["notes"].append(
            "Whisper runs on the CPU with DirectML cards (int8, still fast). "
            "Demucs uses the GPU.")
    return info


def _cpu_name() -> str:
    name = platform.processor() or ""
    if sys.platform.startswith("linux"):
        try:
            for line in Path("/proc/cpuinfo").read_text().splitlines():
                if line.startswith("model name"):
                    return line.split(":", 1)[1].strip()
        except Exception:
            pass
    if sys.platform == "win32":
        try:
            import winreg
            key = winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE,
                                 r"HARDWARE\DESCRIPTION\System\CentralProcessor\0")
            return winreg.QueryValueEx(key, "ProcessorNameString")[0].strip()
        except Exception:
            pass
    return name or platform.machine()


def resolve_torch_device(choice: str, info: dict | None = None):
    """Turn 'auto' / 'cuda' / 'directml' / 'cpu' into (torch_device, label)."""
    torch = _try_import_torch()
    if torch is None:
        raise RuntimeError("PyTorch is not installed in the engine. Open Settings > AI engine and reinstall.")
    choice = (choice or "auto").lower()
    if choice == "auto":
        info = info or detect_info()
        choice = info["recommended"]["separate"]
    if choice.startswith("cuda"):
        if not torch.cuda.is_available():
            raise RuntimeError("CUDA GPU was chosen but CUDA is not available in this engine.")
        idx = int(choice.split(":")[1]) if ":" in choice else 0
        return torch.device("cuda", idx), f"CUDA: {torch.cuda.get_device_name(idx)}"
    if choice.startswith("directml") or choice.startswith("dml"):
        dml = _try_import_dml()
        if dml is None or dml.device_count() == 0:
            raise RuntimeError("DirectML GPU was chosen but torch-directml is not installed or found no GPU.")
        idx = int(choice.split(":")[1]) if ":" in choice else dml.default_device()
        return dml.device(idx), f"DirectML: {dml.device_name(idx)}"
    return torch.device("cpu"), f"CPU ({os.cpu_count()} threads)"


# --------------------------------------------------------------------------
# Demucs: voice / music separation
# --------------------------------------------------------------------------

_PATCHED = False
_SPECTRAL_DEVICE = None   # where the patched Demucs sends its iSTFT output (the device the network runs on)


def patch_demucs_spectral_on_cpu() -> None:
    """DirectML (and some older GPU backends) cannot do complex-number FFTs.

    Demucs then runs the STFT, the complex mask and the inverse STFT on the CPU and
    keeps the big neural network on the GPU. The output goes to _SPECTRAL_DEVICE, which
    cmd_separate sets for every run, so a CPU retry after a GPU failure stays on the CPU.
    """
    global _PATCHED
    if _PATCHED:
        return
    from demucs import htdemucs, hdemucs

    for cls in (htdemucs.HTDemucs, hdemucs.HDemucs):
        orig_spec, orig_mask, orig_ispec = cls._spec, cls._mask, cls._ispec

        def _spec(self, x, _o=orig_spec):
            return _o(self, x.cpu())

        def _mask(self, z, m, _o=orig_mask):
            return _o(self, z.cpu(), m.cpu())

        def _ispec(self, z, length=None, scale=0, _o=orig_ispec):
            out = _o(self, z.cpu(), length, scale)
            dev = _SPECTRAL_DEVICE if _SPECTRAL_DEVICE is not None else next(self.parameters()).device
            return out.to(dev)

        cls._spec, cls._mask, cls._ispec = _spec, _mask, _ispec
    _PATCHED = True


def load_wav(path: str):
    import numpy as np
    import soundfile as sf
    data, sr = sf.read(path, dtype="float32", always_2d=True)  # (frames, ch)
    return np.ascontiguousarray(data.T), sr


def save_wav(path: str, data, sr: int) -> None:
    import numpy as np
    import soundfile as sf
    data = np.clip(data, -1.0, 1.0)
    sf.write(path, data.T, sr, subtype="FLOAT")


CHUNK_SECONDS = 300      # long audio is separated in 5 minute pieces, so memory stays small
CHUNK_PAD = 3.0          # extra seconds on each side of a piece, cut off again (no seams)


def cmd_separate(a) -> dict:
    global _SPECTRAL_DEVICE
    import numpy as np
    import soundfile as sf
    import torch
    from demucs.apply import apply_model

    if a.model_dir:
        os.environ.setdefault("TORCH_HOME", a.model_dir)
        os.environ.setdefault("HF_HOME", a.model_dir)
    if a.threads:
        torch.set_num_threads(a.threads)

    device, label = resolve_torch_device(a.device)
    is_dml = "privateuseone" in str(device) or a.device.lower().startswith(("directml", "dml"))
    if is_dml or a.cpu_spectral:
        patch_demucs_spectral_on_cpu()

    progress(1, f"Loading Demucs model '{a.model}'")
    model = load_demucs(a.model, a.model_dir, getattr(a, "offline", False))
    model.eval()
    msr, mch = model.samplerate, model.audio_channels

    info = sf.info(a.input)
    if info.samplerate != msr:
        raise RuntimeError(f"Expected {msr} Hz audio, got {info.samplerate} Hz")
    total = info.frames
    duration = total / msr
    log(f"Separating {fmt_time(duration)} of audio on {label}")

    names = list(model.sources)
    sub = getattr(model, "models", [model])
    seg = float(a.segment or getattr(sub[0], "segment", 7.8))
    stride = max(1, int((1 - a.overlap) * msr * seg))
    chunk = int(CHUNK_SECONDS * msr)
    pad = int(CHUNK_PAD * msr)
    pieces = list(range(0, total, chunk)) or [0]
    total_calls = sum(len(range(0, min(chunk, total - st) + 2 * pad, stride)) for st in pieces) * max(1, a.shifts) * len(sub)
    done = {"n": 0}
    started = time.time()

    def callback(d):
        if d.get("state") != "end":
            return
        done["n"] += 1
        pct = 3 + 92 * min(1.0, done["n"] / max(1, total_calls))
        elapsed = time.time() - started
        eta = elapsed / done["n"] * max(0, total_calls - done["n"]) if done["n"] else 0
        progress(pct, f"Separating voice and music ({label}), about {fmt_time(eta)} left")

    out_dir = Path(a.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    paths = {"vocals": out_dir / "vocals.wav", "music": out_dir / "music.wav"}
    if a.all_stems:
        for n in names:
            if n != "vocals":
                paths[n] = out_dir / f"{n}.wav"
    tmp = {k: Path(str(v) + ".part") for k, v in paths.items()}
    writers = {k: sf.SoundFile(str(v), "w", samplerate=msr, channels=mch, subtype="FLOAT", format="WAV") for k, v in tmp.items()}

    def separate_piece(mix, dev):
        global _SPECTRAL_DEVICE
        _SPECTRAL_DEVICE = dev
        ref = mix.mean(0)
        mean, std = ref.mean(), ref.std() + 1e-8
        with torch.no_grad():
            out = apply_model(model, ((mix - mean) / std)[None], device=dev, shifts=a.shifts, split=True,
                              overlap=a.overlap, segment=a.segment or None, progress=False,
                              num_workers=0, callback=callback)[0]
        return out.cpu() * std + mean

    used = label
    cur = device
    try:
        with sf.SoundFile(a.input) as src:
            for st in pieces:
                a0, b0 = max(0, st - pad), min(total, st + chunk + pad)
                src.seek(a0)
                block = src.read(b0 - a0, dtype="float32", always_2d=True).T
                if block.shape[0] == 1 and mch == 2:
                    block = np.repeat(block, 2, axis=0)
                elif block.shape[0] > mch:
                    block = block[:mch]
                mix = torch.from_numpy(np.ascontiguousarray(block))
                try:
                    res = separate_piece(mix, cur)
                except Exception as exc:
                    if str(cur) == "cpu" or a.no_fallback:
                        raise
                    log(f"GPU run failed ({exc}); continuing on the CPU.")
                    emit("warning", msg="The GPU could not run Demucs, so the CPU was used instead.", detail=str(exc))
                    cur = torch.device("cpu")
                    used = "CPU (GPU fallback)"
                    res = separate_piece(mix, cur)
                keep = slice(st - a0, st - a0 + min(chunk, total - st))
                res = res[..., keep].numpy()
                vocals = res[names.index("vocals")]
                music = sum(res[i] for i, n in enumerate(names) if n != "vocals")
                writers["vocals"].write(np.clip(vocals, -1, 1).T)
                writers["music"].write(np.clip(music, -1, 1).T)
                for i, n in enumerate(names):
                    if n in writers and n not in ("vocals", "music"):
                        writers[n].write(np.clip(res[i], -1, 1).T)
                del res, mix
    except BaseException:
        for w in writers.values():
            w.close()
        for t in tmp.values():
            try:
                t.unlink()
            except OSError:
                pass
        raise
    for w in writers.values():
        w.close()
    for k in paths:
        os.replace(tmp[k], paths[k])
    elapsed = time.time() - started
    progress(100, "Done")
    return {"stems": {k: str(v) for k, v in paths.items()}, "device": used, "seconds": round(elapsed, 2),
            "audio_seconds": round(duration, 2),
            "speed_x": round(duration / elapsed, 2) if elapsed else None}


# --------------------------------------------------------------------------
# Whisper: speech to subtitles
# --------------------------------------------------------------------------

def _whisper_device(choice: str):
    choice = (choice or "auto").lower()
    try:
        import ctranslate2
        has_cuda = ctranslate2.get_cuda_device_count() > 0
    except Exception:
        has_cuda = False
    if choice.startswith("cuda") or (choice == "auto" and has_cuda):
        if not has_cuda:
            raise RuntimeError("CUDA GPU was chosen but Whisper cannot see a CUDA GPU.")
        idx = int(choice.split(":")[1]) if ":" in choice else 0
        return "cuda", idx
    return "cpu", 0


def load_whisper(model_name: str, device_choice: str, compute: str, threads: int, model_dir: str | None,
                 offline: bool = False):
    snap = ensure_model("whisper", model_name, model_dir, offline) if model_name in WHISPER_REPOS else None
    from faster_whisper import WhisperModel
    device, index = _whisper_device(device_choice)
    if compute in (None, "", "auto"):
        compute = "float16" if device == "cuda" else "int8"
    model_id = str(snap) if snap is not None else WHISPER_MODELS.get(model_name, model_name)
    try:
        model = WhisperModel(model_id, device=device, device_index=index, compute_type=compute,
                             cpu_threads=threads or 0, download_root=model_dir or None)
    except ValueError as exc:
        # older GPUs cannot do float16: fall back to float32 / int8
        if device == "cuda" and "float16" in str(exc).lower():
            compute = "int8_float32"
            model = WhisperModel(model_id, device=device, device_index=index, compute_type=compute,
                                 cpu_threads=threads or 0, download_root=model_dir or None)
        else:
            raise
    log(f"Whisper {model_name} on {device} ({compute})")
    label = "NVIDIA GPU (CUDA)" if device == "cuda" else "CPU"
    return model, label


def cmd_transcribe(a) -> dict:
    progress(1, f"Loading Whisper model '{a.model}' (first time downloads it)")
    try:
        model, label = load_whisper(a.model, a.device, a.compute, a.threads, a.model_dir, a.offline)
    except ModelMissing:
        raise
    except Exception as exc:
        if _whisper_device(a.device)[0] != "cuda" or a.no_fallback:
            raise
        log(f"GPU Whisper failed ({exc}); using the CPU.")
        emit("warning", msg="The GPU could not run Whisper, so the CPU was used instead.", detail=str(exc))
        model, label = load_whisper(a.model, "cpu", "int8", a.threads, a.model_dir, a.offline)

    language = None if a.language in (None, "", "auto") else a.language
    if a.model.endswith(".en"):
        language = "en"
    started = time.time()
    audio = a.input
    if a.input.lower().endswith(".wav"):
        # read the WAV ourselves (the app already made it 16 kHz mono); avoids PyAV problems
        wav, sr = load_wav(a.input)
        audio = wav.mean(axis=0).astype("float32")
        if sr != 16000:
            import numpy as np
            n = int(len(audio) * 16000 / sr)
            audio = np.interp(np.linspace(0, len(audio) - 1, n), np.arange(len(audio)), audio).astype("float32")
    if a.devanagari_for_urdu and language in (None, "ur", "hi"):
        # Roman Urdu is made from Devanagari (it writes the vowels). Urdu and Hindi speech are
        # the same spoken language, so Whisper is asked for Hindi script when it hears either.
        if language is None:
            try:
                import numpy as np
                det = audio if not isinstance(audio, str) else None
                if det is not None:
                    lang, prob, _ = model.detect_language(det[: 16000 * 30])
                    log(f"Detected language: {lang} ({prob:.0%})")
                    language = "hi" if lang in ("ur", "hi") else lang
            except Exception as exc:
                log(f"Language detection failed: {exc}")
        else:
            language = "hi"
    def run(model, label):
        segments, info = model.transcribe(
            audio,
            language=language,
            task=a.task,
            beam_size=a.beam_size,
            vad_filter=not a.no_vad,
            vad_parameters={"min_silence_duration_ms": 400},
            word_timestamps=True,
            initial_prompt=a.prompt or None,
            condition_on_previous_text=False,
        )
        duration = info.duration or 1.0
        log(f"Language: {info.language} ({info.language_probability:.0%}), on {label}")
        out = []
        t0 = time.time()
        # the segments are produced lazily: GPU errors (missing cuDNN, out of memory) show up here
        for seg in segments:
            words = [{"start": round(w.start, 3), "end": round(w.end, 3), "word": w.word,
                      "p": round(w.probability, 3)} for w in (seg.words or [])]
            out.append({"start": round(seg.start, 3), "end": round(seg.end, 3),
                        "text": seg.text.strip(), "words": words})
            elapsed = time.time() - t0
            speed = seg.end / elapsed if elapsed else 0
            eta = (duration - seg.end) / speed if speed else 0
            progress(2 + 96 * min(1.0, seg.end / duration),
                     f"Writing subtitles {fmt_time(seg.end)} / {fmt_time(duration)} on {label}, "
                     f"about {fmt_time(eta)} left")
        return out, info, duration

    try:
        out, info, duration = run(model, label)
    except Exception as exc:
        if "CUDA" not in label.upper() or a.no_fallback:
            raise
        log(f"GPU Whisper failed while writing ({exc}); starting again on the CPU.")
        emit("warning", msg="The GPU could not run Whisper, so the CPU was used instead.", detail=str(exc))
        del model
        model, label = load_whisper(a.model, "cpu", "int8", a.threads, a.model_dir, a.offline)
        out, info, duration = run(model, label)
    elapsed = time.time() - started
    result = {"language": info.language, "duration": round(duration, 3), "device": label,
              "seconds": round(elapsed, 2), "segments": out}
    if a.out:
        Path(a.out).write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")
        result = {k: v for k, v in result.items() if k != "segments"}
        result["out"] = a.out
        result["count"] = len(out)
    progress(100, "Done")
    return result


# --------------------------------------------------------------------------
# benchmark
# --------------------------------------------------------------------------

def _matmul_gflops(torch, device, size=1024, seconds=1.5) -> float:
    a = torch.randn(size, size, device=device)
    b = torch.randn(size, size, device=device)

    def sync():
        if device.type == "cuda":
            torch.cuda.synchronize()
        else:
            _ = (a[0, 0] + 0).item()

    (a @ b).sum().item()  # warm up
    sync()
    n = 0
    t0 = time.perf_counter()
    c = a
    while time.perf_counter() - t0 < seconds:
        c = a @ b
        n += 1
        if n % 4 == 0:
            c[0, 0].item()
    sync()
    dt = time.perf_counter() - t0
    return round(2 * size ** 3 * n / dt / 1e9, 1)


def cmd_benchmark(a) -> dict:
    import numpy as np
    info = detect_info()
    torch = _try_import_torch()
    results = []
    targets = []
    want = [d.strip().lower() for d in (a.devices or "all").split(",")]
    if torch is not None:
        if "all" in want or "cpu" in want:
            targets.append("cpu")
        if info["cuda"]["available"] and ("all" in want or "cuda" in want):
            targets += [f"cuda:{d['index']}" for d in info["cuda"]["devices"]]
        if info["directml"]["available"] and ("all" in want or "directml" in want):
            targets += [f"directml:{d['index']}" for d in info["directml"]["devices"]]
    if a.threads and torch is not None:
        torch.set_num_threads(a.threads)

    steps = max(1, len(targets) * (2 if a.models else 1) + (1 if a.models else 0))
    step = 0
    for t in targets:
        progress(100 * step / steps, f"Raw compute test on {t}")
        row = {"device": t}
        try:
            dev, label = resolve_torch_device(t, info)
            row["label"] = label
            row["gflops"] = _matmul_gflops(torch, dev, size=a.size)
        except Exception as exc:
            row["error"] = str(exc)
        step += 1
        if a.models and "error" not in row:
            progress(100 * step / steps, f"Demucs speed test on {t}")
            try:
                row["demucs_speed_x"] = _bench_demucs(a, t)
            except Exception as exc:
                row["demucs_error"] = str(exc)
            step += 1
        results.append(row)
        log(json.dumps(row))

    whisper = []
    if a.models:
        for dev in (["cpu"] + (["cuda"] if info["whisper_cuda"] else [])):
            progress(100 * step / steps, f"Whisper speed test on {dev}")
            try:
                whisper.append({"device": dev, **_bench_whisper(a, dev)})
            except Exception as exc:
                whisper.append({"device": dev, "error": str(exc)})
        step += 1

    best = None
    ok = [r for r in results if "error" not in r]
    if ok:
        key = "demucs_speed_x" if any("demucs_speed_x" in r for r in ok) else "gflops"
        best = max(ok, key=lambda r: r.get(key, 0))["device"]
    progress(100, "Benchmark done")
    return {"info": info, "results": results, "whisper": whisper, "best_device": best}


def _bench_demucs(a, device_choice: str) -> float:
    import numpy as np
    import torch
    from demucs.apply import apply_model
    if a.model_dir:
        os.environ.setdefault("TORCH_HOME", a.model_dir)
        os.environ.setdefault("HF_HOME", a.model_dir)
    global _SPECTRAL_DEVICE
    dev, _ = resolve_torch_device(device_choice)
    if "privateuseone" in str(dev):
        patch_demucs_spectral_on_cpu()
    _SPECTRAL_DEVICE = dev
    model = load_demucs("htdemucs", a.model_dir)
    model.eval()
    seconds = 10.0
    mix = torch.from_numpy((np.random.RandomState(0).randn(2, int(44100 * seconds)) * 0.1).astype("float32"))
    t0 = time.perf_counter()
    with torch.no_grad():
        apply_model(model, mix[None], device=dev, shifts=1, split=True, overlap=0.25, progress=False)
    return round(seconds / (time.perf_counter() - t0), 2)


def _bench_whisper(a, device: str) -> dict:
    import numpy as np
    model, label = load_whisper(a.whisper_model, device, "auto", a.threads, a.model_dir)
    audio = (np.random.RandomState(1).randn(16000 * 30) * 0.01).astype("float32")
    feats = model.feature_extractor(audio)
    seg = feats[:, : model.feature_extractor.nb_max_frames]
    model.encode(seg)  # warm up
    t0 = time.perf_counter()
    runs = 2
    for _ in range(runs):
        model.encode(seg)
    dt = (time.perf_counter() - t0) / runs
    # rough: on real speech the text decoding takes several times longer than the encoder
    return {"label": label, "model": a.whisper_model, "encoder_seconds_per_30s": round(dt, 3),
            "estimated_speed_x": round(30.0 / (dt * 12), 1)}


# --------------------------------------------------------------------------
# Translation (M2M100, MIT license) and Roman Urdu
# --------------------------------------------------------------------------

TRANSLATION_MODELS = {"m2m100_418M": "facebook/m2m100_418M", "m2m100_1.2B": "facebook/m2m100_1.2B"}

# Devanagari -> Roman Urdu. Hindi and Urdu are one spoken language; Devanagari writes
# the vowels, Urdu script mostly does not, so Roman Urdu is made from Devanagari text.
_CONS = {
    "क": "k", "ख": "kh", "ग": "g", "घ": "gh", "ङ": "n", "च": "ch", "छ": "chh", "ज": "j", "झ": "jh",
    "ञ": "n", "ट": "t", "ठ": "th", "ड": "d", "ढ": "dh", "ण": "n", "त": "t", "थ": "th", "द": "d",
    "ध": "dh", "न": "n", "प": "p", "फ": "f", "ब": "b", "भ": "bh", "म": "m", "य": "y", "र": "r",
    "ल": "l", "व": "w", "श": "sh", "ष": "sh", "स": "s", "ह": "h", "ळ": "l",
    "क़": "q", "ख़": "kh", "ग़": "gh", "ज़": "z", "फ़": "f", "ड़": "r", "ढ़": "rh", "य़": "y",
}
_NUKTA = {"क": "क़", "ख": "ख़", "ग": "ग़", "ज": "ज़", "फ": "फ़", "ड": "ड़", "ढ": "ढ़", "य": "य़"}
_VOWELS = {"अ": "a", "आ": "aa", "इ": "i", "ई": "ee", "उ": "u", "ऊ": "oo", "ऋ": "ri", "ए": "e",
           "ऐ": "ai", "ओ": "o", "औ": "au", "ऑ": "o", "ऍ": "e"}
_MATRAS = {"ा": "aa", "ि": "i", "ी": "ee", "ु": "u", "ू": "oo", "ृ": "ri", "े": "e", "ै": "ai",
           "ो": "o", "ौ": "au", "ॉ": "o", "ॅ": "e"}
_VIRAMA, _NUKTA_SIGN = "्", "़"
_NASAL = {"ं": "n", "ँ": "n"}
_DIGITS = {chr(0x966 + i): str(i) for i in range(10)}
# common words written the way people usually type them
_ROMAN_WORDS = {"है": "hai", "हैं": "hain", "मैं": "main", "में": "mein", "नहीं": "nahi", "यह": "ye",
                "वह": "wo", "क्या": "kya", "और": "aur", "भी": "bhi", "हूँ": "hoon", "हूं": "hoon",
                "कि": "ke", "की": "ki", "का": "ka", "के": "ke", "को": "ko", "से": "se", "पर": "par",
                "तो": "to", "हाँ": "haan", "हां": "haan", "जी": "ji", "आप": "aap", "हम": "hum",
                "तुम": "tum", "था": "tha", "थी": "thi", "थे": "the", "रहा": "raha", "रही": "rahi",
                "रहे": "rahe", "गया": "gaya", "गई": "gayi", "कर": "kar", "करो": "karo", "एक": "aik",
                "अब": "ab", "सब": "sab", "कुछ": "kuch", "बहुत": "bohat", "अच्छा": "acha", "ठीक": "theek",
                "क्यों": "kyun", "कैसे": "kaise", "यहाँ": "yahan", "वहाँ": "wahan", "जब": "jab", "तब": "tab",
                # English words used in Urdu/Hindi
                "वीडियो": "video", "एडिटर": "editor", "सबटाइटल": "subtitle", "सब्टाइटल": "subtitle",
                "सबटाइटल्स": "subtitles", "ऐप": "app", "चैनल": "channel", "फ़ोन": "phone", "फोन": "phone",
                "कंप्यूटर": "computer", "इंटरनेट": "internet", "म्यूज़िक": "music", "म्यूजिक": "music",
                "ओके": "ok", "सॉरी": "sorry", "थैंक": "thank", "प्लीज़": "please", "प्लीज": "please",
                "आवाज़": "awaaz", "आवाज": "awaaz", "ज़िंदगी": "zindagi", "ज़रूर": "zaroor", "शुक्रिया": "shukriya",
                "लिए": "liye", "लिये": "liye", "इसलिए": "is liye", "लेकिन": "lekin", "अगर": "agar", "मुझे": "mujhe",
                "हमें": "humein", "उन्हें": "unhein", "इन्हें": "inhein", "हज़ार": "hazaar", "हजार": "hazaar",
                "पाँच": "paanch", "पांच": "paanch", "सौ": "sau", "ज़्यादा": "zyada", "ज्यादा": "zyada",
                "बात": "baat", "लोग": "log", "लोगों": "logon", "फिर": "phir", "किलोमीटर": "kilometer",
                "पार्क": "park", "बैकग्राउंड": "background", "म्यूज़िक़": "music", "सेटिंग्स": "settings"}


def devanagari_to_roman(text: str) -> str:
    import unicodedata
    # NFD splits precomposed letters such as U+095B (za) into base + nukta, which _roman_word handles
    text = unicodedata.normalize("NFD", text).replace("।", ".").replace("॥", ".")
    out = []
    for token in __import__("re").split(r"(\s+|[^\u0900-\u097F]+)", text):
        if not token:
            continue
        if not any("\u0900" <= ch <= "\u097F" for ch in token):
            out.append(token.replace("।", "."))
            continue
        out.append(_roman_word(token))
    s = "".join(out)
    s = __import__("re").sub(r"([.?!]\s+)([a-z])", lambda m: m.group(1) + m.group(2).upper(), s)
    return s[:1].upper() + s[1:] if s else s


def _roman_word(w: str) -> str:
    import unicodedata
    for key in (w, unicodedata.normalize("NFC", w)):
        if key in _ROMAN_WORDS:
            return _ROMAN_WORDS[key]
    nfd_words = getattr(_roman_word, "_nfd", None)
    if nfd_words is None:
        nfd_words = _roman_word._nfd = {unicodedata.normalize("NFD", k): v for k, v in _ROMAN_WORDS.items()}
    if w in nfd_words:
        return nfd_words[w]
    # syllables: (consonant roman or None, vowel roman, vowel_is_inherent)
    units = []
    i = 0
    while i < len(w):
        ch = w[i]
        if ch in _CONS or ch in _NUKTA:
            if i + 1 < len(w) and w[i + 1] == _NUKTA_SIGN and ch in _NUKTA:
                ch = _NUKTA[ch]
                i += 1
            cons = _CONS.get(ch, "")
            nxt = w[i + 1] if i + 1 < len(w) else ""
            if nxt == _VIRAMA:
                units.append([cons, "", False]); i += 2; continue
            if nxt in _MATRAS:
                units.append([cons, _MATRAS[nxt], False]); i += 2; continue
            units.append([cons, "a", True]); i += 1; continue
        if ch in _VOWELS:
            units.append(["", _VOWELS[ch], False]); i += 1; continue
        if ch in _NASAL and units:
            units[-1][1] += "n"; i += 1; continue
        if ch in _DIGITS:
            units.append([_DIGITS[ch], "", False]); i += 1; continue
        i += 1
    # schwa deletion: last inherent a, and C(a)CV when the syllable before has a vowel
    if units and units[-1][2] and len(units) > 1:
        units[-1][1] = ""
    for k in range(len(units) - 2, 0, -1):
        if units[k][2] and units[k + 1][0] and units[k + 1][1] and units[k - 1][1]:
            units[k][1] = ""
    # Roman Urdu habits: long i/u inside a word are written short (dikhaunga, not dikhaaoonga),
    # and "aa" before a vowel is written "a" (aao -> ao)
    def short(v):
        return "i" + v[2:] if v.startswith("ee") else "u" + v[2:] if v.startswith("oo") else v
    for k in range(1, len(units)):
        if k < len(units) - 1:
            units[k][1] = short(units[k][1])
        if not units[k][0] and units[k][1] and units[k - 1][1] == "aa":
            units[k - 1][1] = "a"
            units[k][1] = short(units[k][1])
    # long vowels at the end are written short
    if units:
        last = units[-1]
        last[1] = {"aa": "a", "ee": "i", "oo": "u"}.get(last[1], last[1])
    return "".join(c + v for c, v, _ in units)


def _translate_texts(texts, source, target, model_name, device_choice, model_dir, offline=False):
    import torch
    from transformers import M2M100ForConditionalGeneration, M2M100Tokenizer
    snap = ensure_model("translation", model_name, model_dir, offline)
    tok = M2M100Tokenizer.from_pretrained(str(snap), local_files_only=True)
    model = M2M100ForConditionalGeneration.from_pretrained(str(snap), local_files_only=True, use_safetensors=False)
    model.eval()
    cpu = torch.device("cpu")

    def back_to_cpu(reason):
        # a failed .to(gpu) can leave part of the model on the GPU: move all of it back
        nonlocal model
        log(f"Translation on the GPU did not work ({reason}); using the CPU.")
        model = model.to(cpu)
        import gc
        gc.collect()
        return cpu, "CPU"

    try:
        dev, label = resolve_torch_device(device_choice)
        if str(dev) != "cpu":
            model = model.to(dev)
    except Exception as exc:
        dev, label = back_to_cpu(exc)
        emit("warning", msg="The GPU could not hold the translator (not enough video memory), so the CPU was used.", detail=str(exc))
    tok.src_lang = source
    out = []
    batch = 8
    for i in range(0, len(texts), batch):
        chunk = texts[i:i + batch]
        enc = tok(chunk, return_tensors="pt", padding=True, truncation=True, max_length=256)
        try:
            enc = {k: v.to(dev) for k, v in enc.items()}
            with torch.no_grad():
                gen = model.generate(**enc, forced_bos_token_id=tok.get_lang_id(target), num_beams=4, max_new_tokens=200)
        except Exception as exc:
            if str(dev) == "cpu":
                raise
            dev, label = back_to_cpu(exc)
            emit("warning", msg="The GPU could not run the translator, so the CPU was used.", detail=str(exc))
            enc = {k: v.to(dev) for k, v in enc.items()}
            with torch.no_grad():
                gen = model.generate(**enc, forced_bos_token_id=tok.get_lang_id(target), num_beams=4, max_new_tokens=200)
        out += tok.batch_decode(gen, skip_special_tokens=True)
        progress(5 + 90 * min(1.0, (i + batch) / max(1, len(texts))), f"Translating subtitles {min(len(texts), i + batch)} / {len(texts)} on {label}")
    return out, label


def _estimate_words(start, end, text):
    """Translated text has no word timings: spread the words over the segment by length."""
    words = text.split()
    if not words:
        return []
    total = sum(len(w) + 1 for w in words)
    t, res = start, []
    for k, w in enumerate(words):
        d = (end - start) * (len(w) + 1) / total
        res.append({"start": round(t, 3), "end": round(t + d, 3), "word": (" " if k else "") + w, "p": 0})
        t += d
    return res


def cmd_translate(a) -> dict:
    """Translate a subtitles JSON (from 'transcribe') to another language, or to Roman Urdu."""
    data = json.loads(Path(a.input).read_text(encoding="utf-8"))
    segs = data["segments"]
    source = a.source if a.source not in (None, "", "auto") else data.get("language", "en")
    target = a.target
    started = time.time()
    label = "-"
    if target == "roman-ur":
        if source == "hi":
            texts = [s["text"] for s in segs]
        else:
            progress(2, "Translating to Hindi/Urdu first")
            texts, label = _translate_texts([s["text"] for s in segs], source, "hi", a.model, a.device, a.model_dir, a.offline)
        new = [devanagari_to_roman(t) for t in texts]
    elif target == source:
        new = [s["text"] for s in segs]
    else:
        progress(2, f"Loading translation model {a.model} (first time downloads it)")
        new, label = _translate_texts([s["text"] for s in segs], source, target, a.model, a.device, a.model_dir, a.offline)
    import re as _re
    if target in ("ur", "fa", "ps", "ar"):
        # punctuation of Arabic-script languages
        new = [_re.sub(r"\?", "؟", _re.sub(r",", "،", t)) for t in new]
        if target in ("ur", "ps"):
            new = [_re.sub(r"\.(\s|$)", "۔\\1", t) for t in new]
    for s, t in zip(segs, new):
        s["original"] = s["text"]
        s["text"] = t.strip()
        s["words"] = _estimate_words(s["start"], s["end"], s["text"])
        s["words_estimated"] = True
    data["language"] = target
    data["source_language"] = source
    Path(a.out or a.input).write_text(json.dumps(data, ensure_ascii=False, indent=1), encoding="utf-8")
    progress(100, "Done")
    return {"out": a.out or a.input, "count": len(segs), "target": target, "source": source,
            "device": label, "seconds": round(time.time() - started, 2)}


# --------------------------------------------------------------------------
# AI voice changer (OpenVoice V2 tone colour converter, MIT)
# --------------------------------------------------------------------------

def speech_seconds(x, sr, frame=0.02):
    import numpy as np
    n = int(frame * sr)
    if len(x) < n:
        return 0.0
    f = x[: len(x) // n * n].reshape(-1, n)
    rms = np.sqrt((f ** 2).mean(axis=1))
    return float((rms > max(0.01, 0.15 * float(np.percentile(rms, 95)))).sum() * frame)


def median_pitch(x, sr):
    """Median voice pitch in Hz (autocorrelation on loud frames), 0 if unknown."""
    import numpy as np
    n, hop = 2048, 1024
    lo, hi = int(sr / 450), int(sr / 70)
    found = []
    for i in range(0, max(0, len(x) - n), hop):
        f = x[i:i + n]
        if float(np.sqrt((f ** 2).mean())) < 0.02:
            continue
        f = f - f.mean()
        spec = np.fft.rfft(f, 2 * n)
        c = np.fft.irfft(spec * np.conj(spec))[:n]
        if c[0] <= 0:
            continue
        k = lo + int(np.argmax(c[lo:hi]))
        if c[k] > 0.4 * c[0]:
            found.append(sr / k)
    return float(np.median(found)) if len(found) >= 5 else 0.0


def pitch_shift(x, semitones):
    """Pitch shift that keeps the length: phase-vocoder stretch, then resample (good enough as input to the voice model)."""
    import numpy as np
    import torch
    if abs(semitones) < 0.01 or len(x) < 4096:
        return x
    r = 2 ** (semitones / 12)
    n_fft, hop = 1024, 256
    win = torch.hann_window(n_fft)
    D = torch.stft(torch.from_numpy(np.ascontiguousarray(x, dtype=np.float32)), n_fft, hop, window=win, return_complex=True).numpy()
    steps = np.arange(0, D.shape[1] - 1, 1 / r)
    c = steps.astype(int)
    a = (steps - c)[None, :]
    mag = (1 - a) * np.abs(D[:, c]) + a * np.abs(D[:, c + 1])
    adv = 2 * np.pi * hop * np.arange(D.shape[0]) / n_fft
    dphi = np.angle(D[:, c + 1]) - np.angle(D[:, c]) - adv[:, None]
    dphi -= 2 * np.pi * np.round(dphi / (2 * np.pi))
    phase = np.angle(D[:, :1]) + np.cumsum(np.concatenate([np.zeros((D.shape[0], 1)), (adv[:, None] + dphi)[:, :-1]], axis=1), axis=1)
    S = torch.from_numpy((mag * np.exp(1j * phase)).astype(np.complex64))
    y = torch.istft(S, n_fft, hop, window=win).numpy()
    return np.interp(np.linspace(0, len(y) - 1, len(x)), np.arange(len(y)), y).astype(np.float32)


def split_at_pauses(x, sr, min_pause=0.25, max_len=20.0, frame=0.02):
    """[(start, end)] sample ranges that cover x, cut in the middle of pauses, at most max_len seconds."""
    import numpy as np
    n = int(frame * sr)
    if len(x) < n * 4:
        return [(0, len(x))]
    f = x[: len(x) // n * n].reshape(-1, n)
    rms = np.sqrt((f ** 2).mean(axis=1))
    loud = float(np.percentile(rms, 95))
    quiet = rms < max(0.004, 0.06 * loud)
    cuts = []
    i = 0
    need = int(min_pause / frame)
    while i < len(quiet):
        if quiet[i]:
            j = i
            while j < len(quiet) and quiet[j]:
                j += 1
            if j - i >= need and i > 0 and j < len(quiet):
                cuts.append((i + j) // 2 * n)
            i = j
        else:
            i += 1
    bounds = [0] + cuts + [len(x)]
    out = []
    limit = int(max_len * sr)
    for s0, s1 in zip(bounds, bounds[1:]):
        while s1 - s0 > limit:   # long speech without a pause: cut at the quietest frame near the limit
            lo, hi = s0 + limit // 2, s0 + limit
            fr = np.arange(lo // n, min(hi // n, len(rms)))
            cut = int(fr[np.argmin(rms[fr])] * n) if len(fr) else hi
            out.append((s0, cut))
            s0 = cut
        out.append((s0, s1))
    return out


def cmd_voice_convert(a) -> dict:
    import numpy as np
    import soundfile as sf
    import torch
    started = time.time()
    snap = ensure_model("voice", "openvoice_v2", a.model_dir, a.offline)
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    import ve_voice
    if a.threads:
        torch.set_num_threads(a.threads)
    device = "cpu"
    label = "CPU"
    if a.device.lower().startswith(("cuda", "auto")) and torch.cuda.is_available():
        device, label = "cuda", f"CUDA: {torch.cuda.get_device_name(0)}"
    progress(2, "Loading the AI voice model")
    try:
        conv = ve_voice.ToneColorConverter(str(snap / "converter"), device)
    except Exception as exc:
        if device == "cpu":
            raise
        log(f"GPU voice model failed ({exc}); using the CPU.")
        device, label = "cpu", "CPU"
        conv = ve_voice.ToneColorConverter(str(snap / "converter"), device)
    sr = conv.sr

    def load(path, limit=None):
        x, rate = sf.read(path, dtype="float32", always_2d=True)
        x = x.mean(axis=1)
        if rate != sr:
            raise ValueError(f"{path} must be {sr} Hz mono (the app prepares it)")
        if limit:
            x = x[: int(limit * sr)]
        peak = float(np.abs(x).max()) if len(x) else 0.0
        return np.clip(x, -1.0, 1.0), peak

    src, _ = load(a.input)
    ref, ref_peak = load(a.reference, 60)
    if len(ref) < sr * 3 or ref_peak < 0.01:
        raise ValueError("The voice sample is too short or silent. Use at least 5 seconds of clear speech.")

    def speech_pieces(x, seconds=8.0, keep=8):
        n = int(seconds * sr)
        pieces = [x[i:i + n] for i in range(0, max(1, len(x) - n // 2), n)]
        pieces = [p for p in pieces if len(p) > sr and float(np.sqrt((p ** 2).mean())) > 0.01]
        pieces.sort(key=lambda p: -float(np.sqrt((p ** 2).mean())))
        return pieces[:keep] or [x[: n]]

    progress(5, "Learning the voices")
    tgt_se = conv.embedding(speech_pieces(ref))
    global_se = conv.embedding(speech_pieces(src))
    tgt_f0 = median_pitch(ref, sr)

    # Split the voice track at pauses, so each sentence (often one speaker) is changed with its own
    # source voice print. One print for the whole track would shift every speaker by the same amount.
    segments = split_at_pauses(src, sr)
    out = np.zeros(len(src), dtype=np.float32)
    total = max(1, len(src))
    local_used = shifted = 0
    fade = int(0.01 * sr)
    for k, (s0, s1) in enumerate(segments):
        piece = src[s0:s1]
        if float(np.abs(piece).max()) < 0.003:
            continue
        # the voice model keeps most of the speaker's own pitch: move each part to the new voice's pitch first
        seg_f0 = median_pitch(piece, sr) if tgt_f0 else 0.0
        if seg_f0 and a.match_pitch:
            # moving down by much blurs the words more than moving up, so it is limited more
            semis = max(-a.pitch_clamp_down, min(a.pitch_clamp, a.pitch_amount * 12 * math.log2(tgt_f0 / seg_f0)))
            if abs(semis) >= 1.0:
                piece = pitch_shift(piece, semis)
                shifted += 1
        speech = speech_seconds(piece, sr)
        if speech >= 1.5:
            try:
                src_se = conv.embedding([piece]) * 0.8 + global_se * 0.2
                local_used += 1
            except Exception:
                src_se = global_se
        else:
            src_se = global_se
        padded = piece if len(piece) >= 4096 else np.pad(piece, (0, 4096 - len(piece)))
        y = conv.convert(padded, src_se, tgt_se, tau=a.tau)[: len(piece)]
        if len(y) < len(piece):
            y = np.pad(y, (0, len(piece) - len(y)))
        if len(y) > 2 * fade:
            y[:fade] *= np.linspace(0, 1, fade, dtype=np.float32)
            y[-fade:] *= np.linspace(1, 0, fade, dtype=np.float32)
        out[s0:s1] = y
        elapsed = time.time() - started
        eta = elapsed / max(1e-6, s1 / total) - elapsed
        progress(8 + 90 * s1 / total, f"Changing the voice {fmt_time(s1 / sr)} / {fmt_time(len(src) / sr)} on {label}, about {fmt_time(eta)} left")
    log(f"Voice changed in {len(segments)} parts ({local_used} with their own voice print, {shifted} moved to the new pitch).")
    peak = float(np.abs(out).max()) if len(out) else 0.0
    if peak > 0.99:
        out *= 0.99 / peak
    sf.write(a.out, out, sr, subtype="PCM_16")
    return {"out": a.out, "device": label, "seconds": round(time.time() - started, 2), "audio_seconds": round(len(src) / sr, 2)}


# --------------------------------------------------------------------------
# models
# --------------------------------------------------------------------------

def cmd_models(a) -> dict:
    models = []
    for kind, name, mb, use in MODEL_CATALOG:
        st = model_status(kind, name, a.model_dir)
        models.append({"kind": kind, "name": name, "size_mb": mb, "use": use, **st})
    return {"model_dir": a.model_dir, "models": models}


def cmd_download(a) -> dict:
    names = [n for n in a.name.split(",") if n]
    for n in names:
        kind = a.kind
        if kind == "auto":
            kind = next((k for k, nn, _, _ in MODEL_CATALOG if nn == n), None)
            if kind is None:
                raise ValueError(f"unknown model {n}")
        progress(0, f"Downloading {n}")
        download_model(kind, n, a.model_dir)
    progress(100, "Downloaded")
    return {"downloaded": names}


# --------------------------------------------------------------------------

def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(prog="ve_engine", description=__doc__,
                                formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--version", action="version", version=ENGINE_VERSION)
    sub = p.add_subparsers(dest="cmd", required=True)

    def common(sp):
        sp.add_argument("--device", default="auto", help="auto | cpu | cuda[:N] | directml[:N]")
        sp.add_argument("--threads", type=int, default=0, help="CPU threads, 0 = all")
        sp.add_argument("--model-dir", default=None, help="where models are stored")
        sp.add_argument("--no-fallback", action="store_true", help="fail instead of falling back to CPU")
        sp.add_argument("--offline", action="store_true", help="never download models")

    sp = sub.add_parser("detect")

    sp = sub.add_parser("transcribe")
    common(sp)
    sp.add_argument("--input", required=True)
    sp.add_argument("--model", default="small.en")
    sp.add_argument("--compute", default="auto", help="auto | int8 | float16 | float32 | int8_float16")
    sp.add_argument("--language", default="en")
    sp.add_argument("--task", default="transcribe", choices=["transcribe", "translate"])
    sp.add_argument("--beam-size", type=int, default=5)
    sp.add_argument("--no-vad", action="store_true")
    sp.add_argument("--prompt", default="", help="names / words to help spelling")
    sp.add_argument("--devanagari-for-urdu", action="store_true", help="write Urdu/Hindi speech in Devanagari (for Roman Urdu)")
    sp.add_argument("--out", default=None, help="write segments JSON here")

    sp = sub.add_parser("separate")
    common(sp)
    sp.add_argument("--input", required=True)
    sp.add_argument("--out-dir", required=True)
    sp.add_argument("--model", default="htdemucs")
    sp.add_argument("--shifts", type=int, default=1, help="1 = fast, 2-5 = better quality, slower")
    sp.add_argument("--overlap", type=float, default=0.25)
    sp.add_argument("--segment", type=float, default=0, help="seconds per chunk, 0 = model default")
    sp.add_argument("--all-stems", action="store_true")
    sp.add_argument("--cpu-spectral", action="store_true", help=argparse.SUPPRESS)

    sp = sub.add_parser("translate")
    sp.add_argument("--input", required=True, help="subtitles JSON written by 'transcribe'")
    sp.add_argument("--out", default=None)
    sp.add_argument("--source", default="auto")
    sp.add_argument("--target", required=True, help="language code (ur, ar, hi, es, ...) or roman-ur")
    sp.add_argument("--model", default="m2m100_418M")
    sp.add_argument("--device", default="auto")
    sp.add_argument("--model-dir", default=None)
    sp.add_argument("--offline", action="store_true", help="never download models")

    sp = sub.add_parser("benchmark")
    sp.add_argument("--devices", default="all")
    sp.add_argument("--threads", type=int, default=0)
    sp.add_argument("--size", type=int, default=1024)
    sp.add_argument("--models", action="store_true", help="also time real Demucs and Whisper")
    sp.add_argument("--whisper-model", default="base.en")
    sp.add_argument("--model-dir", default=None)

    sp = sub.add_parser("voice-convert")
    common(sp)
    sp.add_argument("--input", required=True, help="voice to change (22050 Hz mono wav)")
    sp.add_argument("--reference", required=True, help="sample of the new voice (22050 Hz mono wav)")
    sp.add_argument("--out", required=True)
    sp.add_argument("--tau", type=float, default=0.3)
    sp.add_argument("--pitch-amount", type=float, default=0.5, help="part of the pitch gap to close before conversion")
    sp.add_argument("--pitch-clamp", type=float, default=6.0, help="largest pitch move up, in semitones")
    sp.add_argument("--pitch-clamp-down", type=float, default=3.0, help="largest pitch move down, in semitones")
    sp.add_argument("--no-match-pitch", dest="match_pitch", action="store_false", help="keep each speaker's own pitch")

    sp = sub.add_parser("models")
    sp.add_argument("--model-dir", default=None)

    sp = sub.add_parser("download")
    sp.add_argument("--kind", choices=["whisper", "demucs", "translation", "auto"], default="auto")
    sp.add_argument("--name", required=True)
    sp.add_argument("--model-dir", default=None)
    return p


def main(argv=None) -> int:
    args = build_parser().parse_args(argv)
    os.environ.setdefault("HF_HUB_DISABLE_PROGRESS_BARS", "1")   # we report progress ourselves
    os.environ.setdefault("HF_HUB_DISABLE_TELEMETRY", "1")
    sys.stdout = _StdoutToLog()  # anything printed by libraries becomes a log line
    try:
        if args.cmd == "detect":
            res = detect_info()
        elif args.cmd == "transcribe":
            res = cmd_transcribe(args)
        elif args.cmd == "separate":
            res = cmd_separate(args)
        elif args.cmd == "translate":
            res = cmd_translate(args)
        elif args.cmd == "benchmark":
            res = cmd_benchmark(args)
        elif args.cmd == "voice-convert":
            res = cmd_voice_convert(args)
        elif args.cmd == "models":
            res = cmd_models(args)
        elif args.cmd == "download":
            res = cmd_download(args)
        else:
            raise SystemExit(2)
        emit("result", **res)
        return 0
    except ModelMissing as exc:
        emit("error", msg=str(exc), code="model_missing")
        return 3
    except KeyboardInterrupt:
        emit("error", msg="Cancelled")
        return 130
    except Exception as exc:
        emit("error", msg=str(exc) or exc.__class__.__name__, detail=traceback.format_exc())
        return 1
    finally:
        sys.stdout = _stdout


if __name__ == "__main__":
    sys.exit(main())
