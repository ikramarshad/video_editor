using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VideoEditor;

public sealed record MediaInfo(double Duration, int Width, int Height, double Fps, bool HasAudio, bool HasVideo,
    string VideoCodec, string AudioCodec)
{
    public bool BrowserPlayable(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var okContainer = ext is ".mp4" or ".m4v" or ".mov" or ".webm";
        var okVideo = !HasVideo || VideoCodec is "h264" or "vp8" or "vp9" or "av1";
        var okAudio = !HasAudio || AudioCodec is "aac" or "mp3" or "opus" or "vorbis";
        return okContainer && okVideo && okAudio;
    }
}

/// <summary>Everything that runs FFmpeg / FFprobe.</summary>
public static class FFmpeg
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string? FindFfmpeg()
    {
        var s = AppSettings.Current.FfmpegPath;
        if (!string.IsNullOrWhiteSpace(s) && File.Exists(s)) return s;
        var local = Path.Combine(AppPaths.FfmpegDir, "ffmpeg.exe");
        if (File.Exists(local)) return local;
        var beside = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
        if (File.Exists(beside)) return beside;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var p = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    public static string Exe => FindFfmpeg() ?? throw new InvalidOperationException("FFmpeg is not installed yet. Open Settings > Engine and click 'Download FFmpeg'.");
    public static string Probe
    {
        get
        {
            var dir = Path.GetDirectoryName(Exe)!;
            var win = Path.Combine(dir, "ffprobe.exe");
            return File.Exists(win) ? win : Path.Combine(dir, "ffprobe");
        }
    }

    public static async Task<MediaInfo> ProbeAsync(string file, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(Probe, new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", file }, ct);
        if (r.ExitCode != 0) throw new InvalidOperationException("This file could not be read: " + r.StdErr.Trim());
        using var doc = JsonDocument.Parse(r.StdOut);
        var root = doc.RootElement;
        double dur = 0;
        if (root.TryGetProperty("format", out var fmt) && fmt.TryGetProperty("duration", out var d))
            double.TryParse(d.GetString(), NumberStyles.Float, Inv, out dur);
        int w = 0, h = 0; double fps = 30; bool hasA = false, hasV = false; string vc = "", ac = "";
        foreach (var s in root.GetProperty("streams").EnumerateArray())
        {
            var type = s.GetProperty("codec_type").GetString();
            if (type == "video" && !hasV && !(s.TryGetProperty("disposition", out var disp) && disp.TryGetProperty("attached_pic", out var ap) && ap.GetInt32() == 1))
            {
                hasV = true;
                w = s.GetProperty("width").GetInt32();
                h = s.GetProperty("height").GetInt32();
                vc = s.GetProperty("codec_name").GetString() ?? "";
                if (s.TryGetProperty("avg_frame_rate", out var fr))
                {
                    var p = (fr.GetString() ?? "30/1").Split('/');
                    if (p.Length == 2 && double.TryParse(p[0], NumberStyles.Float, Inv, out var a) && double.TryParse(p[1], NumberStyles.Float, Inv, out var b) && b > 0 && a > 0)
                        fps = a / b;
                }
                // phone videos: rotation means width/height are swapped on screen
                if (s.TryGetProperty("side_data_list", out var sdl))
                    foreach (var sd in sdl.EnumerateArray())
                        if (sd.TryGetProperty("rotation", out var rot) && Math.Abs(rot.GetDouble()) % 180 == 90)
                            (w, h) = (h, w);
            }
            if (type == "audio" && !hasA) { hasA = true; ac = s.GetProperty("codec_name").GetString() ?? ""; }
        }
        return new MediaInfo(dur, w, h, fps, hasA, hasV, vc, ac);
    }

    /// <summary>Runs ffmpeg and reports progress 0..100 from its -progress output.</summary>
    public static async Task RunAsync(IEnumerable<string> args, double duration, IProgress<(double pct, string msg)>? progress,
        string label, CancellationToken ct, string? workDir = null)
    {
        var all = new List<string> { "-hide_banner", "-y", "-nostdin", "-progress", "pipe:1", "-stats_period", "0.5" };
        all.AddRange(args);
        double speed = 0;
        var r = await ProcessRunner.RunAsync(Exe, all, ct, line =>
        {
            if (line.StartsWith("speed=") && double.TryParse(line[6..].TrimEnd('x', ' '), NumberStyles.Float, Inv, out var sp)) speed = sp;
            if (line.StartsWith("out_time_us=") && long.TryParse(line[12..], out var us) && duration > 0)
            {
                var t = us / 1_000_000.0;
                var left = speed > 0 ? (duration - t) / speed : 0;
                progress?.Report((Math.Min(99.5, 100 * t / duration),
                    $"{label} {Fmt.Time(t)} / {Fmt.Time(duration)}" + (speed > 0 ? $" ({speed:0.#}x, about {Fmt.Time(left)} left)" : "")));
            }
        }, null, workDir);
        if (r.ExitCode != 0)
        {
            var tail = string.Join("\n", r.StdErr.Trim().Split('\n').TakeLast(6));
            throw new InvalidOperationException($"FFmpeg failed ({label}):\n{tail}");
        }
        progress?.Report((100, label + " done"));
    }

    public static Task ExtractWavAsync(string input, string output, int rate, int channels, double duration,
        IProgress<(double, string)>? p, CancellationToken ct) =>
        RunAsync(new[] { "-i", input, "-vn", "-map", "0:a:0", "-ac", channels.ToString(), "-ar", rate.ToString(), "-c:a", "pcm_s16le", output },
            duration, p, "Reading audio", ct);

    public static readonly (string Key, string Label, string Ext, string[] Args)[] AudioFormats =
    {
        ("mp3", "MP3 (small, plays everywhere)", ".mp3", new[] { "-c:a", "libmp3lame", "-q:a", "2" }),
        ("m4a", "M4A / AAC", ".m4a", new[] { "-c:a", "aac", "-b:a", "BITRATE" }),
        ("wav", "WAV (lossless, big)", ".wav", new[] { "-c:a", "pcm_s16le" }),
        ("flac", "FLAC (lossless, smaller)", ".flac", new[] { "-c:a", "flac" }),
        ("opus", "Opus", ".opus", new[] { "-c:a", "libopus", "-b:a", "BITRATE" }),
    };

    public static string[] AudioCodecArgs(string key) =>
        AudioFormats.First(f => f.Key == key).Args.Select(a => a == "BITRATE" ? AppSettings.Current.AudioBitrate : a).ToArray();

    // ---------------- video encoders ----------------

    public static readonly string[] KnownEncoders = { "h264_nvenc", "h264_amf", "h264_qsv", "libx264" };

    public static string EncoderLabel(string e) => e switch
    {
        "h264_nvenc" => "NVIDIA NVENC (GPU)",
        "h264_amf" => "AMD AMF (GPU)",
        "h264_qsv" => "Intel Quick Sync (GPU)",
        "libx264" => "x264 (CPU, best quality)",
        _ => e,
    };

    static List<string>? _workingEncoders;
    static string? _filters;

    /// <summary>True when this FFmpeg build has the filter (e.g. rubberband for better pitch changes).</summary>
    public static async Task<bool> HasFilterAsync(string name, CancellationToken ct)
    {
        if (_filters == null)
        {
            var r = await ProcessRunner.RunAsync(Exe, new[] { "-hide_banner", "-filters" }, ct);
            _filters = r.StdOut;
        }
        return Regex.IsMatch(_filters, $@"\s{Regex.Escape(name)}\s");
    }

    /// <summary>Encoders that are in this FFmpeg build AND really work on this PC (a 1 second test encode).</summary>
    public static async Task<List<string>> WorkingEncodersAsync(CancellationToken ct, bool refresh = false)
    {
        if (_workingEncoders != null && !refresh) return _workingEncoders;
        var list = new List<string>();
        var r = await ProcessRunner.RunAsync(Exe, new[] { "-hide_banner", "-encoders" }, ct);
        foreach (var e in KnownEncoders)
        {
            if (!Regex.IsMatch(r.StdOut, $@"\s{e}\s")) continue;
            var t = await ProcessRunner.RunAsync(Exe, new[] { "-hide_banner", "-v", "error", "-f", "lavfi", "-i", "color=c=black:s=640x360:d=0.5",
                "-c:v", e, "-pix_fmt", "yuv420p", "-f", "null", "-" }, ct);
            if (t.ExitCode == 0) list.Add(e);
        }
        _workingEncoders = list;
        return list;
    }

    public static async Task<string> PickEncoderAsync(CancellationToken ct)
    {
        var want = AppSettings.Current.VideoEncoder;
        var ok = await WorkingEncodersAsync(ct);
        if (want != "auto" && ok.Contains(want)) return want;
        foreach (var e in KnownEncoders) if (ok.Contains(e)) return e;
        return "libx264";
    }

    public static string[] EncoderArgs(string enc, int q) => enc switch
    {
        "h264_nvenc" => new[] { "-c:v", enc, "-preset", "p5", "-rc", "vbr", "-cq", (q + 1).ToString(), "-b:v", "0" },
        "h264_amf" => new[] { "-c:v", enc, "-quality", "balanced", "-rc", "cqp", "-qp_i", q.ToString(), "-qp_p", (q + 2).ToString() },
        "h264_qsv" => new[] { "-c:v", enc, "-preset", "medium", "-global_quality", (q + 1).ToString() },
        _ => new[] { "-c:v", "libx264", "-preset", "medium", "-crf", q.ToString() },
    };

    /// <summary>Small fast H.264 copy used for preview when the original cannot play in the preview window.</summary>
    public static async Task MakePreviewProxyAsync(string input, string output, MediaInfo info, IProgress<(double, string)>? p, CancellationToken ct)
    {
        var args = new List<string> { "-i", input };
        if (info.HasVideo) args.AddRange(new[] { "-vf", "scale='if(gt(iw,ih),-2,720)':'if(gt(iw,ih),720,-2)'", "-c:v", "libx264", "-preset", "veryfast", "-crf", "26", "-pix_fmt", "yuv420p" });
        if (info.HasAudio) args.AddRange(new[] { "-c:a", "aac", "-b:a", "128k" });
        args.AddRange(new[] { "-movflags", "+faststart", output });
        await RunAsync(args, info.Duration, p, "Making preview copy", ct);
    }

    public static string Num(double d) => d.ToString("0.####", Inv);
}

// --------------------------------------------------------------------------------------------
// GPU detection (works without the AI engine, straight from Windows)
// --------------------------------------------------------------------------------------------

public sealed record GpuInfo(string Name, string Vendor, double MemoryGb, string Driver, string ComputeCapability)
{
    public override string ToString()
    {
        var mem = MemoryGb > 0 ? $", {MemoryGb:0.#} GB" : "";
        var cc = ComputeCapability.Length > 0 ? $", CUDA {ComputeCapability}" : "";
        return $"{Name} ({Vendor}{mem}{cc})";
    }
}

public static class GpuDetect
{
    public static async Task<List<GpuInfo>> DetectAsync(CancellationToken ct)
    {
        var list = new List<GpuInfo>();
        try
        {
            var ps = "Get-CimInstance Win32_VideoController | Select-Object Name,AdapterRAM,DriverVersion,PNPDeviceID | ConvertTo-Json -Compress";
            var r = await ProcessRunner.RunAsync("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-Command", ps }, ct);
            if (r.ExitCode == 0 && r.StdOut.Trim().Length > 0)
            {
                using var doc = JsonDocument.Parse(r.StdOut);
                var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : new() { doc.RootElement };
                foreach (var it in items)
                {
                    var name = it.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "";
                    var pnp = it.TryGetProperty("PNPDeviceID", out var pn) ? pn.GetString() ?? "" : "";
                    if (name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) || name.Contains("Remote", StringComparison.OrdinalIgnoreCase)) continue;
                    double mem = 0;
                    if (it.TryGetProperty("AdapterRAM", out var ram) && ram.ValueKind == JsonValueKind.Number) mem = ram.GetDouble() / 1024 / 1024 / 1024;
                    var drv = it.TryGetProperty("DriverVersion", out var dv) ? dv.GetString() ?? "" : "";
                    var vendor = pnp.Contains("VEN_10DE") ? "NVIDIA" : pnp.Contains("VEN_1002") || pnp.Contains("VEN_1022") ? "AMD" : pnp.Contains("VEN_8086") ? "Intel" : "Other";
                    list.Add(new GpuInfo(name, vendor, Math.Round(mem, 1), drv, ""));
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Write("GPU detect (Windows) failed: " + ex.Message); }

        // nvidia-smi gives the real memory size and the CUDA compute capability
        try
        {
            var r = await ProcessRunner.RunAsync("nvidia-smi", new[] { "--query-gpu=name,memory.total,driver_version,compute_cap", "--format=csv,noheader,nounits" }, ct);
            if (r.ExitCode == 0)
            {
                list.RemoveAll(g => g.Vendor == "NVIDIA");
                foreach (var line in r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var p = line.Split(',').Select(x => x.Trim()).ToArray();
                    if (p.Length < 4) continue;
                    double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var mb);
                    list.Insert(0, new GpuInfo(p[0], "NVIDIA", Math.Round(mb / 1024, 1), p[2], p[3]));
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* no NVIDIA driver tools */ }
        return list;
    }

    /// <summary>Which engine package fits this PC best.</summary>
    public static (string flavor, string why) Recommend(List<GpuInfo> gpus)
    {
        var nv = gpus.FirstOrDefault(g => g.Vendor == "NVIDIA" && double.TryParse(g.ComputeCapability, NumberStyles.Float, CultureInfo.InvariantCulture, out var cc) && cc >= 5.0);
        if (nv != null)
            return ("cuda", $"{nv.Name} supports CUDA {nv.ComputeCapability}: the fastest option.");
        var oldNv = gpus.FirstOrDefault(g => g.Vendor == "NVIDIA");
        if (oldNv != null)
            return ("directml", $"{oldNv.Name} is too old for current CUDA builds (or its driver is old), so DirectML is used. Updating the NVIDIA driver can enable CUDA.");
        var any = gpus.FirstOrDefault(g => g.Vendor is "AMD" or "Intel");
        if (any != null)
            return ("directml", $"{any.Name} works through DirectML (any DirectX 12 GPU).");
        return ("cpu", "No usable GPU was found, so everything runs on the CPU.");
    }
}

// --------------------------------------------------------------------------------------------
// The Python AI engine (Whisper + Demucs)
// --------------------------------------------------------------------------------------------

public static class Engine
{
    public static string InstallMarker => Path.Combine(AppPaths.VenvDir, "install.ok");

    /// <summary>True only after a complete install (version 1.0 installs have no marker but saved their flavor).</summary>
    public static bool Installed => File.Exists(AppPaths.EnginePython) &&
        (File.Exists(InstallMarker) || AppSettings.Current.EngineFlavor.Length > 0 || Environment.GetEnvironmentVariable("VE_ENGINE_PYTHON") is { Length: > 0 });

    /// <summary>Writes the engine script that is built into the exe next to the engine's Python.</summary>
    public static void DeployScript()
    {
        Directory.CreateDirectory(AppPaths.EngineDir);
        DeployResource("ve_engine.py", AppPaths.EngineScript);
        DeployResource("ve_voice.py", Path.Combine(AppPaths.EngineDir, "ve_voice.py"));
    }

    static void DeployResource(string name, string path)
    {
        using var s = typeof(Engine).Assembly.GetManifestResourceStream(name);
        if (s == null) return;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var bytes = ms.ToArray();
        if (!File.Exists(path) || !File.ReadAllBytes(path).SequenceEqual(bytes))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }
    }

    /// <summary>Writes a built-in voice sample (made with the Kokoro voices, Apache 2.0) and returns its path.</summary>
    public static string DeployVoiceReference(string id)
    {
        var path = Path.Combine(AppPaths.EngineDir, "voices", id + ".flac");
        DeployResource($"voices.{id}.flac", path);
        if (!File.Exists(path)) throw new InvalidOperationException($"The built-in voice '{id}' is missing from this app.");
        return path;
    }

    /// <summary>
    /// uv's python.exe in the venv has the full path of the base Python built in, so the engine breaks
    /// when its folder moves. Swap it for CPython's own venv launcher, which reads "home" from
    /// pyvenv.cfg, and point "home" at the real Python folder. Returns true when it changed something.
    /// </summary>
    public static bool MakeVenvRelocatable(string venvDir, string engineDir)
    {
        var cfg = Path.Combine(venvDir, "pyvenv.cfg");
        var scripts = Path.Combine(venvDir, "Scripts");
        if (!File.Exists(cfg) || !Directory.Exists(scripts)) return false;
        var pyRoot = Path.Combine(engineDir, "python");
        if (!Directory.Exists(pyRoot)) return false;
        // the real install (cpython-3.11.18-...), not the "cpython-3.11-..." link next to it
        var baseDir = Directory.GetDirectories(pyRoot, "cpython-3.11.*")
            .Where(d => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(d), @"^cpython-3\.11\.\d+-")
                        && File.Exists(Path.Combine(d, "python.exe"))
                        && !new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint))
            .OrderByDescending(d => d).FirstOrDefault();
        if (baseDir == null) return false;
        var launcherDir = Path.Combine(baseDir, "Lib", "venv", "scripts", "nt");
        if (!File.Exists(Path.Combine(launcherDir, "python.exe"))) return false;
        var changed = false;
        var lines = File.ReadAllLines(cfg).ToList();
        var home = "home = " + baseDir;
        var idx = lines.FindIndex(l => l.TrimStart().StartsWith("home", StringComparison.OrdinalIgnoreCase));
        if (idx < 0) { lines.Insert(0, home); changed = true; }
        else if (lines[idx] != home) { lines[idx] = home; changed = true; }
        if (changed) File.WriteAllLines(cfg, lines);
        foreach (var exe in new[] { "python.exe", "pythonw.exe" })
        {
            var src = Path.Combine(launcherDir, exe);
            var dst = Path.Combine(scripts, exe);
            if (!File.Exists(src)) continue;
            if (File.Exists(dst) && new FileInfo(dst).Length == new FileInfo(src).Length) continue;
            File.Copy(src, dst, true);
            changed = true;
        }
        if (changed) Log.Write($"Engine launcher set to {baseDir}");
        return changed;
    }

    static bool _repairTried;

    public static List<string> DeviceArgs()
    {
        var s = AppSettings.Current;
        var a = new List<string> { "--device", s.Device, "--model-dir", AppPaths.ModelsDir };
        if (s.CpuThreads > 0) a.AddRange(new[] { "--threads", s.CpuThreads.ToString() });
        if (!s.FallbackToCpu) a.Add("--no-fallback");
        return a;
    }

    /// <summary>Runs an engine command. Returns the "result" JSON. Throws with the engine's error message.</summary>
    public static async Task<JsonElement> RunAsync(IEnumerable<string> args, IProgress<(double, string)>? p, CancellationToken ct,
        Action<string>? onWarning = null)
    {
        if (!Installed) throw new InvalidOperationException("The AI engine is not installed yet. Open Settings > Engine and click 'Install AI engine'.");
        DeployScript();
        var argList = args.ToList();
        if (argList.Count > 0 && argList[0] is "transcribe" or "separate" or "translate" && !AppSettings.Current.AllowModelDownloads)
            argList.Add("--offline");
        args = argList;
        JsonElement? result = null;
        string? error = null, detail = null, code = null;
        var env = new Dictionary<string, string>
        {
            ["HF_HOME"] = Path.Combine(AppPaths.ModelsDir, "hf"),
            ["TORCH_HOME"] = Path.Combine(AppPaths.ModelsDir, "torch"),
            ["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1",
        };
        var r = await ProcessRunner.RunAsync(AppPaths.EnginePython, new[] { "-I", AppPaths.EngineScript }.Concat(args), ct, line =>
        {
            if (!line.StartsWith("{")) { Log.Write("engine: " + line); return; }
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                switch (root.GetProperty("type").GetString())
                {
                    case "progress": p?.Report((root.GetProperty("pct").GetDouble(), root.GetProperty("msg").GetString() ?? "")); break;
                    case "log": Log.Write("engine: " + root.GetProperty("msg").GetString()); break;
                    case "warning":
                        var w = root.GetProperty("msg").GetString() ?? "";
                        Log.Write("WARNING: " + w);
                        onWarning?.Invoke(w);
                        break;
                    case "result": result = root.Clone(); break;
                    case "error":
                        error = root.GetProperty("msg").GetString();
                        detail = root.TryGetProperty("detail", out var d) ? d.GetString() : null;
                        code = root.TryGetProperty("code", out var c) ? c.GetString() : null;
                        break;
                }
            }
            catch { Log.Write("engine: " + line); }
        }, line => Log.Write("engine: " + line), AppPaths.EngineDir, env);
        if (detail != null) Log.Write(detail);
        if (error == null && result == null && !_repairTried && OperatingSystem.IsWindows()
            && (r.StdErr + r.StdOut).Contains("trampoline failed", StringComparison.OrdinalIgnoreCase))
        {
            // the engine folder moved and its launcher still points at the old place: fix it and try once more
            _repairTried = true;
            if (MakeVenvRelocatable(AppPaths.VenvDir, AppPaths.EngineDir))
                return await RunAsync(args, p, ct, onWarning);
        }
        if (code == "model_missing") throw new ModelMissingException(error ?? "A model is not downloaded.");
        if (error != null) throw new InvalidOperationException(error);
        if (r.ExitCode != 0 || result == null)
            throw new InvalidOperationException("The AI engine stopped unexpectedly. " + string.Join("\n", r.StdErr.Trim().Split('\n').TakeLast(4)));
        return result.Value;
    }
}

public sealed class ModelMissingException : Exception
{
    public ModelMissingException(string msg) : base(msg) { }
}

/// <summary>Downloads FFmpeg and installs the AI engine (Python + PyTorch + Whisper + Demucs) with uv.</summary>
public static class EngineInstaller
{
    // Fixed versions with checksums: a working install today keeps working next year.
    public const string FfmpegUrl = "https://github.com/GyanD/codexffmpeg/releases/download/8.0/ffmpeg-8.0-essentials_build.zip";
    public const string FfmpegSha256 = "647e467caf82b9fa200a562769b5ff4d736aaf725804ed2c64ea9752106fa569";
    public const string UvUrl = "https://github.com/astral-sh/uv/releases/download/0.14.0/uv-x86_64-pc-windows-msvc.zip";
    public const string UvSha256 = "4599e5fcab7f4eb1c1524c2ead0a95f825971b5d32015cdc22477193b4b7e27f";
    const string TorchVersion = "2.4.1";

    public static readonly (string Key, string Label, string Size)[] Flavors =
    {
        ("cuda", "NVIDIA GPU (CUDA 12)", "about 3 GB download"),
        ("directml", "Any DirectX 12 GPU: AMD, Intel, older NVIDIA (DirectML)", "about 400 MB download"),
        ("cpu", "CPU only", "about 300 MB download"),
    };

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };

    static async Task DownloadAsync(string url, string file, IProgress<(double, string)> p, string label, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? 0;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(file);
        var buf = new byte[1 << 16];
        long got = 0; int n; var last = DateTime.MinValue;
        while ((n = await src.ReadAsync(buf, ct)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            got += n;
            if ((DateTime.Now - last).TotalMilliseconds > 300)
            {
                last = DateTime.Now;
                p.Report((total > 0 ? 100.0 * got / total : 0, $"{label}: {got / 1048576.0:0} MB" + (total > 0 ? $" of {total / 1048576.0:0} MB" : "")));
            }
        }
    }

    public static async Task InstallFfmpegAsync(IProgress<(double, string)> p, CancellationToken ct)
    {
        Directory.CreateDirectory(AppPaths.FfmpegDir);
        var zip = Path.Combine(AppPaths.DataRoot, "ffmpeg-download.zip");
        await DownloadAsync(FfmpegUrl, zip, p, "Downloading FFmpeg", ct);
        VerifySha256(zip, FfmpegSha256, "FFmpeg");
        p.Report((99, "Unpacking FFmpeg"));
        using (var archive = ZipFile.OpenRead(zip))
        {
            foreach (var e in archive.Entries)
            {
                var name = Path.GetFileName(e.FullName);
                if (name is "ffmpeg.exe" or "ffprobe.exe" || (e.FullName.Contains("/bin/") && name.EndsWith(".dll")))
                    e.ExtractToFile(Path.Combine(AppPaths.FfmpegDir, name), true);
                if (name is "LICENSE" or "LICENSE.txt" or "README.txt") e.ExtractToFile(Path.Combine(AppPaths.FfmpegDir, name), true);
            }
        }
        File.Delete(zip);
        AppSettings.Current.FfmpegPath = Path.Combine(AppPaths.FfmpegDir, "ffmpeg.exe");
        AppSettings.Current.Save();
        p.Report((100, "FFmpeg ready"));
    }

    public static async Task InstallEngineAsync(string flavor, IProgress<(double, string)> p, Action<string> log, CancellationToken ct)
    {
        Directory.CreateDirectory(AppPaths.EngineDir);
        var needMb = DataLocation.EngineMb(flavor) + DataLocation.EngineInstallExtraMb(flavor);
        var free = DataLocation.FreeBytes(AppPaths.EngineDir);
        if (free >= 0 && free < needMb * 1048576L)
            throw new InvalidOperationException($"Not enough free space on {Path.GetPathRoot(AppPaths.EngineDir)}: the AI engine needs about {Fmt.Mb(needMb)} while installing, {Fmt.Bytes(free)} is free. Pick another drive in step 1.");
        if (!File.Exists(AppPaths.UvExe))
        {
            var zip = Path.Combine(AppPaths.EngineDir, "uv.zip");
            await DownloadAsync(UvUrl, zip, new Progress<(double, string)>(x => p.Report((x.Item1 * 0.05, x.Item2))), "Downloading installer (uv)", ct);
            VerifySha256(zip, UvSha256, "uv");
            using (var a = ZipFile.OpenRead(zip))
                foreach (var e in a.Entries)
                    if (Path.GetFileName(e.FullName) == "uv.exe") e.ExtractToFile(AppPaths.UvExe, true);
            File.Delete(zip);
        }
        var env = new Dictionary<string, string>
        {
            ["UV_PYTHON_INSTALL_DIR"] = Path.Combine(AppPaths.EngineDir, "python"),
            ["UV_CACHE_DIR"] = Path.Combine(AppPaths.EngineDir, "uv-cache"),
            ["UV_LINK_MODE"] = "copy",
        };
        async Task Uv(double pctFrom, double pctTo, string label, params string[] args)
        {
            p.Report((pctFrom, label));
            int lines = 0;
            var r = await ProcessRunner.RunAsync(AppPaths.UvExe, args, ct, s => { log(s); }, s =>
            {
                log(s);
                lines++;
                p.Report((Math.Min(pctTo - 1, pctFrom + (pctTo - pctFrom) * (1 - 1.0 / (1 + lines / 15.0))), label + "  " + (s.Length > 80 ? s[..80] : s)));
            }, AppPaths.EngineDir, env);
            if (r.ExitCode != 0) throw new InvalidOperationException($"{label} failed:\n" + string.Join("\n", r.StdErr.Trim().Split('\n').TakeLast(8)));
        }

        // Install into a new folder and switch only when everything works, so a failed
        // download never breaks an engine that was working before.
        var newVenv = AppPaths.VenvDir + ".new";
        if (Directory.Exists(newVenv)) Directory.Delete(newVenv, true);
        await Uv(6, 15, "Getting Python 3.11", "venv", "--python", "3.11", "--seed", newVenv);
        var py = Path.Combine(newVenv, "Scripts", "python.exe");
        var torchArgs = flavor switch
        {
            "cuda" => new[] { "pip", "install", "--python", py, $"torch=={TorchVersion}", "--index-url", "https://download.pytorch.org/whl/cu121" },
            "directml" => new[] { "pip", "install", "--python", py, $"torch=={TorchVersion}", "torchvision==0.19.1", "torch-directml==0.2.5.dev240914" },
            _ => new[] { "pip", "install", "--python", py, $"torch=={TorchVersion}", "--index-url", "https://download.pytorch.org/whl/cpu" },
        };
        await Uv(15, 70, "Installing PyTorch (" + flavor + ")", torchArgs);
        var lockFile = Path.Combine(AppPaths.EngineDir, "requirements-lock.txt");
        using (var rs = typeof(Engine).Assembly.GetManifestResourceStream("requirements-lock.txt")!)
        using (var fs = File.Create(lockFile)) rs.CopyTo(fs);
        await Uv(70, 94, "Installing Whisper, Demucs and the translator", "pip", "install", "--python", py,
            "--require-hashes", "--no-deps", "-r", lockFile);
        p.Report((95, "Checking the engine"));
        var check = await ProcessRunner.RunAsync(py, new[] { "-I", "-c", "import torch, faster_whisper, demucs, transformers, soundfile; print(torch.__version__)" }, ct, log, log);
        if (check.ExitCode != 0)
            throw new InvalidOperationException("The engine was installed but does not start:\n" + string.Join("\n", check.StdErr.Trim().Split('\n').TakeLast(6)));
        p.Report((97, "Switching to the new engine"));
        if (Directory.Exists(AppPaths.VenvDir))
        {
            var old = AppPaths.VenvDir + ".old";
            if (Directory.Exists(old)) Directory.Delete(old, true);
            Directory.Move(AppPaths.VenvDir, old);
            try { Directory.Delete(old, true); } catch { /* a file may be in use; removed next time */ }
        }
        Directory.Move(newVenv, AppPaths.VenvDir);
        try { Engine.MakeVenvRelocatable(AppPaths.VenvDir, AppPaths.EngineDir); }
        catch (Exception ex) { log("Could not switch to the movable launcher: " + ex.Message); }
        File.WriteAllText(Engine.InstallMarker, flavor);
        File.WriteAllText(TranslationMarker, "ok");
        DeployScript();
        AppSettings.Current.EngineFlavor = flavor;
        AppSettings.Current.Save();
        // the downloaded packages are no longer needed (several GB for CUDA)
        try { Directory.Delete(Path.Combine(AppPaths.EngineDir, "uv-cache"), true); } catch (Exception ex) { log("Could not remove the download cache: " + ex.Message); }
        p.Report((100, "AI engine ready"));
    }

    static void VerifySha256(string file, string expected, string what)
    {
        using var fs = File.OpenRead(file);
        var got = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
        if (got == expected) return;
        fs.Dispose();
        File.Delete(file);
        throw new InvalidOperationException($"The {what} download is damaged or was changed (checksum does not match). Try again.");
    }

    static void DeployScript() => Engine.DeployScript();

    static string TranslationMarker => Path.Combine(AppPaths.EngineDir, "translation.ok");

    /// <summary>Engines installed by version 1.0 lack the translator packages: add them once, from the
    /// same hash-checked lock file as a fresh install.</summary>
    public static async Task EnsureTranslationAsync(IProgress<(double, string)> p, CancellationToken ct)
    {
        if (File.Exists(TranslationMarker) || Environment.GetEnvironmentVariable("VE_ENGINE_PYTHON") is { Length: > 0 }) return;
        if (!File.Exists(AppPaths.UvExe))
            throw new InvalidOperationException("The AI engine is from an older version and needs the translator. Open Tools > AI engine setup and click 'Reinstall AI engine'.");
        p.Report((10, "Adding the offline translator to the AI engine (one time)"));
        var env = new Dictionary<string, string>
        {
            ["UV_PYTHON_INSTALL_DIR"] = Path.Combine(AppPaths.EngineDir, "python"),
            ["UV_CACHE_DIR"] = Path.Combine(AppPaths.EngineDir, "uv-cache"),
            ["UV_LINK_MODE"] = "copy",
        };
        var lockFile = Path.Combine(AppPaths.EngineDir, "requirements-lock.txt");
        using (var rs = typeof(Engine).Assembly.GetManifestResourceStream("requirements-lock.txt")!)
        using (var fs = File.Create(lockFile)) rs.CopyTo(fs);
        var r = await ProcessRunner.RunAsync(AppPaths.UvExe, new[] { "pip", "install", "--python", AppPaths.EnginePython, "--require-hashes", "--no-deps", "-r", lockFile },
            ct, null, l => Log.Write("uv: " + l), AppPaths.EngineDir, env);
        if (r.ExitCode != 0) throw new InvalidOperationException("Could not add the translator to the AI engine.\n" + string.Join("\n", r.StdErr.Trim().Split('\n').TakeLast(5)));
        File.WriteAllText(TranslationMarker, "ok");
        try { Directory.Delete(Path.Combine(AppPaths.EngineDir, "uv-cache"), true); } catch { }
        p.Report((100, "Translator added"));
    }
}
