"""Quick engine checks that need no model downloads.  Run:  python -m pytest engine/tests"""
import json, math, subprocess, sys, wave, struct
from pathlib import Path

ENGINE = Path(__file__).resolve().parents[1] / "ve_engine.py"


def run(*args):
    out = subprocess.run([sys.executable, "-I", str(ENGINE), *args], capture_output=True, text=True, timeout=600)
    lines = [json.loads(l) for l in out.stdout.splitlines() if l.startswith("{")]
    return lines[-1], lines


def write_wav(path, seconds=3, sr=44100):
    with wave.open(str(path), "wb") as w:
        w.setnchannels(2); w.setsampwidth(2); w.setframerate(sr)
        w.writeframes(b"".join(struct.pack("<hh", int(8000 * math.sin(i / 20)), int(8000 * math.sin(i / 25))) for i in range(sr * seconds)))


def test_detect():
    res, _ = run("detect")
    assert res["type"] == "result" and res["cpu"]["threads"] >= 1
    assert res["recommended"]["separate"] in ("cpu", "cuda", "directml")


def test_benchmark_cpu():
    res, _ = run("benchmark", "--devices", "cpu", "--size", "256")
    assert res["results"][0]["gflops"] > 0


def test_separate_pipeline(tmp_path):
    wav = tmp_path / "in.wav"; write_wav(wav)
    for extra in ([], ["--cpu-spectral"]):  # second run = the DirectML code path, on the CPU
        res, lines = run("separate", "--input", str(wav), "--out-dir", str(tmp_path / "out"), "--model", "demucs_unittest", *extra)
        assert res["type"] == "result", res
        assert Path(res["stems"]["vocals"]).exists() and Path(res["stems"]["music"]).exists()
        assert any(l["type"] == "progress" for l in lines)


def test_bad_input_reports_error(tmp_path):
    res, _ = run("separate", "--input", str(tmp_path / "missing.wav"), "--out-dir", str(tmp_path), "--model", "demucs_unittest")
    assert res["type"] == "error" and res["msg"]


def test_directml_patch_cpu_retry():
    """After the DirectML patch, a CPU retry must keep every tensor on the CPU (tester report #1)."""
    import importlib.util, torch
    spec = importlib.util.spec_from_file_location("ve_engine", ENGINE)
    v = importlib.util.module_from_spec(spec); spec.loader.exec_module(v)
    from demucs.pretrained import get_model
    from demucs.apply import apply_model
    v.patch_demucs_spectral_on_cpu()
    model = get_model("demucs_unittest")
    v._SPECTRAL_DEVICE = torch.device("cpu")
    out = apply_model(model, torch.randn(1, 2, 44100 * 2) * 0.1, device="cpu", shifts=0)
    assert out.device.type == "cpu"


def test_roman_urdu():
    import importlib.util
    spec = importlib.util.spec_from_file_location("ve_engine", ENGINE)
    v = importlib.util.module_from_spec(spec); spec.loader.exec_module(v)
    assert v.devanagari_to_roman("आप कैसे हैं? मैं ठीक हूँ।") == "Aap kaise hain? Main theek hoon."
    assert v.devanagari_to_roman("मुझे समझ नहीं आया") == "Mujhe samajh nahi aaya"


def test_model_store_detects_half_downloads(tmp_path):
    """A model is only 'installed' when every file is there (tester report 2, N2); offline mode never downloads."""
    import importlib.util
    spec = importlib.util.spec_from_file_location("ve_engine", ENGINE)
    v = importlib.util.module_from_spec(spec); spec.loader.exec_module(v)
    snap = tmp_path / "models--Systran--faster-whisper-tiny" / "snapshots" / "abc"
    snap.mkdir(parents=True)
    for f in ("config.json", "model.bin", "tokenizer.json"):
        (snap / f).write_text("x")
    st = v.model_status("whisper", "tiny", str(tmp_path))
    assert not st["installed"] and st["partial"]
    try:
        v.ensure_model("whisper", "tiny", str(tmp_path), offline=True)
        assert False, "should refuse"
    except v.ModelMissing as exc:
        assert "not downloaded" in str(exc)
    (snap / "vocabulary.txt").write_text("x")
    assert v.model_status("whisper", "tiny", str(tmp_path))["installed"]
    assert v.ensure_model("whisper", "tiny", str(tmp_path), offline=True) == snap


def test_pkg_resources_shim(monkeypatch):
    """Windows ctranslate2 4.5 imports pkg_resources; setuptools 81+ removed it (user's PC, 2026-12-26)."""
    import importlib.util, sys
    monkeypatch.setitem(sys.modules, "pkg_resources", None)  # makes 'import pkg_resources' fail
    spec = importlib.util.spec_from_file_location("ve_engine_shim", ENGINE)
    v = importlib.util.module_from_spec(spec); spec.loader.exec_module(v)
    import pkg_resources
    import json as _j
    assert pkg_resources.resource_filename("json", "").endswith("json")
