using System.Text.Json;

namespace VideoEditor;

/// <summary>One opened video and everything made for it.</summary>
public sealed class VideoProject
{
    public string Path { get; }
    public MediaInfo Info { get; }
    public string Cache { get; }
    public string PreviewPath { get; set; }
    public List<Cue> Cues { get; set; } = new();
    public List<Cue> Segments { get; set; } = new();   // raw Whisper output, kept for re-styling
    public double MusicLevel { get; set; } = 0.25;     // 0 = removed, 1 = original
    public double VoiceLevel { get; set; } = 1.0;
    public VoiceEffect Fx { get; set; } = new();

    public string VocalsPath => System.IO.Path.Combine(Cache, "stems", "vocals.wav");
    public string MusicPath => System.IO.Path.Combine(Cache, "stems", "music.wav");
    public bool HasStems => File.Exists(VocalsPath) && File.Exists(MusicPath);
    string CuesFile => System.IO.Path.Combine(Cache, "subtitles.json");
    string SegmentsFile => System.IO.Path.Combine(Cache, "segments.json");

    public VideoProject(string path, MediaInfo info)
    {
        Path = path;
        Info = info;
        Cache = AppPaths.CacheFor(path);
        PreviewPath = path;
    }

    public string Name => System.IO.Path.GetFileName(Path);

    public void SaveCues()
    {
        try
        {
            File.WriteAllText(CuesFile, JsonSerializer.Serialize(Cues, AppSettings.Json));
            File.WriteAllText(SegmentsFile, JsonSerializer.Serialize(Segments, AppSettings.Json));
        }
        catch (Exception ex) { Log.Write("Autosave failed: " + ex.Message); }
    }

    public bool LoadSavedCues()
    {
        try
        {
            if (File.Exists(CuesFile)) Cues = JsonSerializer.Deserialize<List<Cue>>(File.ReadAllText(CuesFile), AppSettings.Json) ?? new();
            if (File.Exists(SegmentsFile)) Segments = JsonSerializer.Deserialize<List<Cue>>(File.ReadAllText(SegmentsFile), AppSettings.Json) ?? new();
            return Cues.Count > 0;
        }
        catch { return false; }
    }

    /// <summary>Re-cuts the captions from the raw Whisper words (after changing style / reel mode).</summary>
    public void RebuildCues(SubtitleStyle st)
    {
        var s = AppSettings.Current;
        if (Segments.Count == 0) return;
        // never more characters per line than really fit on this video at this font size
        var fit = st.CharsThatFit(Info.Width, Info.Height);
        var maxChars = Math.Min(s.MaxCharsPerLine, fit);
        Cues = st.ReelMode && Segments.Any(x => x.Words.Count > 0)
            ? Captioner.ReelCaptions(Segments, s.ReelWordsPerCaption, Math.Min(18, fit))
            : Captioner.FromSegments(Segments, maxChars, s.MaxLines);
    }
}

public sealed class Job
{
    public string Name { get; init; } = "";
    public string Status { get; set; } = "Waiting";
    public double Percent { get; set; }
    public string Message { get; set; } = "";
    public string? OutputPath { get; set; }
    public DateTime? Started { get; set; }
    public DateTime? Finished { get; set; }
    public CancellationTokenSource Cts { get; } = new();
    public Func<Job, IProgress<(double, string)>, CancellationToken, Task> Work { get; init; } = (_, _, _) => Task.CompletedTask;
    public Action<Job>? OnDone { get; init; }
    public bool IsActive => Status is "Waiting" or "Running";
}

/// <summary>Runs jobs one after another (AI work uses all the GPU/CPU anyway).</summary>
public sealed class JobQueue
{
    readonly List<Job> _jobs = new();
    readonly SynchronizationContext _ui;
    bool _running;

    public event Action<Job>? Changed;
    public event Action<Job, Exception>? Failed;
    public event Action<string>? Warning;
    public IReadOnlyList<Job> Jobs => _jobs;
    public bool AnyActive => _jobs.Any(j => j.IsActive);
    /// <summary>The app's queue (one per app), so dialogs can check that no job is using the engine.</summary>
    public static JobQueue? Main { get; private set; }

    public JobQueue(SynchronizationContext ui) { _ui = ui; Main ??= this; }

    public Job Add(string name, Func<Job, IProgress<(double, string)>, CancellationToken, Task> work, Action<Job>? onDone = null)
    {
        var job = new Job { Name = name, Work = work, OnDone = onDone };
        _jobs.Add(job);
        Raise(job);
        _ = PumpAsync();
        return job;
    }

    public void Cancel(Job j)
    {
        if (!j.IsActive) return;
        j.Cts.Cancel();
        if (j.Status == "Waiting") { j.Status = "Cancelled"; Raise(j); }
    }

    public void RaiseWarning(string w) => _ui.Post(_ => Warning?.Invoke(w), null);

    void Raise(Job j) => _ui.Post(_ => Changed?.Invoke(j), null);

    async Task PumpAsync()
    {
        if (_running) return;
        _running = true;
        try
        {
            while (true)
            {
                var job = _jobs.FirstOrDefault(j => j.Status == "Waiting");
                if (job == null) break;
                job.Status = "Running";
                job.Started = DateTime.Now;
                Raise(job);
                var last = DateTime.MinValue;
                var prog = new Progress<(double, string)>(x =>
                {
                    job.Percent = x.Item1;
                    job.Message = x.Item2;
                    if ((DateTime.Now - last).TotalMilliseconds > 150 || x.Item1 >= 100) { last = DateTime.Now; Raise(job); }
                });
                try
                {
                    await Task.Run(() => job.Work(job, prog, job.Cts.Token));
                    job.Status = "Done";
                    job.Percent = 100;
                    var took = DateTime.Now - job.Started.Value;
                    job.Message = $"Finished in {Fmt.Time(took.TotalSeconds)}" + (job.OutputPath != null ? $": {System.IO.Path.GetFileName(job.OutputPath)}" : "");
                    Log.Write($"Job done: {job.Name} ({took.TotalSeconds:0.0}s)");
                    _ui.Post(_ => job.OnDone?.Invoke(job), null);
                }
                catch (OperationCanceledException)
                {
                    job.Status = "Cancelled";
                    job.Message = "Cancelled";
                }
                catch (Exception ex)
                {
                    job.Status = "Failed";
                    job.Message = ex.Message.Split('\n')[0];
                    Log.Write($"Job failed: {job.Name}: {ex}");
                    _ui.Post(_ => Failed?.Invoke(job, ex), null);
                }
                job.Finished = DateTime.Now;
                Raise(job);
            }
        }
        finally { _running = false; }
    }
}

/// <summary>The actual work: subtitles, voice/music split, audio export, video export.</summary>
public static class Workflows
{
    /// <summary>Maps 0-100 of a step onto a part of the whole job. Synchronous, so reports never arrive out of order.</summary>
    static IProgress<(double, string)> Scale(IProgress<(double, string)> p, double from, double to) =>
        new SyncProgress(x => p.Report((from + (to - from) * Math.Clamp(x.Item1, 0, 100) / 100.0, x.Item2)));

    sealed class SyncProgress : IProgress<(double, string)>
    {
        readonly Action<(double, string)> _a;
        public SyncProgress(Action<(double, string)> a) => _a = a;
        public void Report((double, string) v) => _a(v);
    }

    /// <summary>Makes vocals.wav + music.wav with Demucs (cached per video).</summary>
    public static async Task EnsureStemsAsync(VideoProject pr, IProgress<(double, string)> p, CancellationToken ct, Action<string>? warn = null)
    {
        var s = AppSettings.Current;
        var stemsDir = System.IO.Path.Combine(pr.Cache, "stems");
        var marker = System.IO.Path.Combine(stemsDir, "model.txt");
        var want = $"{s.DemucsModel}|{s.DemucsShifts}";
        if (pr.HasStems && File.Exists(marker) && File.ReadAllText(marker) == want)
        {
            p.Report((100, "Voice and music already separated (cached)"));
            return;
        }
        Directory.CreateDirectory(stemsDir);
        var wav = System.IO.Path.Combine(pr.Cache, "audio-44k.wav");
        try
        {
            await FFmpeg.ExtractWavAsync(pr.Path, wav, 44100, 2, pr.Info.Duration, Scale(p, 0, 5), ct);
            var args = new List<string> { "separate", "--input", wav, "--out-dir", stemsDir, "--model", s.DemucsModel, "--shifts", s.DemucsShifts.ToString() };
            args.AddRange(Engine.DeviceArgs());
            var res = await Engine.RunAsync(args, Scale(p, 5, 100), ct, warn);
            File.WriteAllText(marker, want);
            if (res.TryGetProperty("device", out var dev)) Log.Write($"Demucs ran on {dev.GetString()} at {res.GetProperty("speed_x")}x real time");
        }
        finally { TryDelete(wav); }
    }

    static void TryDelete(string f) { try { if (File.Exists(f)) File.Delete(f); } catch { } }

    public static async Task GenerateSubtitlesAsync(VideoProject pr, SubtitleStyle st, IProgress<(double, string)> p, CancellationToken ct, Action<string>? warn = null)
    {
        var wav = System.IO.Path.Combine(pr.Cache, "speech-16k.wav");
        try { await GenerateSubtitlesCoreAsync(pr, st, wav, p, ct, warn); }
        finally { TryDelete(wav); }
    }

    static async Task GenerateSubtitlesCoreAsync(VideoProject pr, SubtitleStyle st, string wav, IProgress<(double, string)> p, CancellationToken ct, Action<string>? warn)
    {
        var s = AppSettings.Current;
        if (!pr.Info.HasAudio) throw new InvalidOperationException("This video has no sound track.");
        double from = 0;
        if (s.CleanVoiceBeforeSubtitles)
        {
            await EnsureStemsAsync(pr, Scale(p, 0, 45), ct, warn);
            await FFmpeg.ExtractWavAsync(pr.VocalsPath, wav, 16000, 1, pr.Info.Duration, Scale(p, 45, 48), ct);
            from = 48;
        }
        else
        {
            await FFmpeg.ExtractWavAsync(pr.Path, wav, 16000, 1, pr.Info.Duration, Scale(p, 0, 4), ct);
            from = 4;
        }
        var outJson = System.IO.Path.Combine(pr.Cache, "whisper.json");
        var plan = PlanLanguages(s);
        var args = new List<string> { "transcribe", "--input", wav, "--out", outJson, "--model", plan.Model,
            "--compute", s.WhisperCompute, "--beam-size", s.BeamSize.ToString(),
            "--language", s.SpeechLanguage, "--task", plan.Task };
        if (plan.Devanagari) args.Add("--devanagari-for-urdu");
        if (!string.IsNullOrWhiteSpace(s.SpellingHints)) args.AddRange(new[] { "--prompt", s.SpellingHints });
        args.AddRange(Engine.DeviceArgs());
        var whisperEnd = plan.Translate ? 80 : 100;
        Log.Write($"Subtitles: speech={s.SpeechLanguage}, output={s.SubtitleLanguage}, model={plan.Model}, task={plan.Task}, translate step={plan.Translate}");
        // the transcript is kept: if only a later step fails (or only the output language changes),
        // the long Whisper step is not run again
        var keyFile = outJson + ".key";
        var wavInfo = new FileInfo(wav);
        var key = string.Join("|", args.Where(a => a != wav && a != outJson)) + $"|{wavInfo.Length}|clean={s.CleanVoiceBeforeSubtitles}|{pr.Path}|{pr.Info.Duration:0.00}";
        if (File.Exists(outJson) && File.Exists(keyFile) && File.ReadAllText(keyFile) == key)
        {
            Log.Write("Using the saved transcript (same video and settings).");
            p.Report((whisperEnd, "Using the saved transcript"));
        }
        else
        {
            if (File.Exists(keyFile)) File.Delete(keyFile);
            await Engine.RunAsync(args, Scale(p, from, whisperEnd), ct, warn);
            File.WriteAllText(keyFile, key);
        }
        var finalJson = outJson;
        if (plan.Translate)
        {
            await EngineInstaller.EnsureTranslationAsync(Scale(p, 80, 82), ct);
            finalJson = System.IO.Path.Combine(pr.Cache, "translated.json");
            var targs = new List<string> { "translate", "--input", outJson, "--out", finalJson, "--target", s.SubtitleLanguage,
                "--model", s.TranslationModel, "--model-dir", AppPaths.ModelsDir, "--device", s.Device };
            await Engine.RunAsync(targs, Scale(p, 82, 100), ct, warn);
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(finalJson));
        var segs = new List<Cue>();
        foreach (var seg in doc.RootElement.GetProperty("segments").EnumerateArray())
        {
            var c = new Cue
            {
                Start = seg.GetProperty("start").GetDouble(),
                End = seg.GetProperty("end").GetDouble(),
                Text = seg.GetProperty("text").GetString() ?? "",
            };
            foreach (var w in seg.GetProperty("words").EnumerateArray())
                c.Words.Add(new Word { Start = w.GetProperty("start").GetDouble(), End = w.GetProperty("end").GetDouble(), Text = w.GetProperty("word").GetString() ?? "" });
            segs.Add(c);
        }
        pr.Segments = segs;
        pr.RebuildCues(st);
        pr.SaveCues();
    }

    public sealed record LanguagePlan(string Model, string Task, bool Translate, bool Devanagari);

    /// <summary>Which Whisper model and steps give the subtitles in the chosen language.</summary>
    public static LanguagePlan PlanLanguages(AppSettings s)
    {
        var speech = s.SpeechLanguage;
        var target = s.SubtitleLanguage;
        var model = speech == "en" ? s.WhisperModel : s.WhisperModelOther;
        if (speech != "en" && Languages.EnglishOnly(model)) model = model.Replace(".en", "");
        var task = "transcribe";
        var translate = false;
        var devanagari = false;
        if (target == "en" && speech != "en")
        {
            if (Languages.CanTranslate(model)) task = "translate"; else translate = true;
        }
        else if (target == Languages.RomanUrdu)
        {
            devanagari = true;
            translate = true;   // the translate step turns Devanagari into Roman letters (or translates first)
        }
        else if (target != Languages.Same && target != speech) translate = true;
        return new LanguagePlan(model, task, translate, devanagari);
    }

    /// <summary>The ffmpeg filter that mixes voice and music at the chosen levels (input 1 = vocals, 2 = music).</summary>
    static string MixFilter(VideoProject pr, string voiceChain = "", double? voice = null, double? music = null) =>
        $"[1:a]{(voiceChain.Length > 0 ? voiceChain + "," : "")}aresample=48000,volume={FFmpeg.Num(voice ?? pr.VoiceLevel)}[v];[2:a]aresample=48000,volume={FFmpeg.Num(music ?? pr.MusicLevel)}[m];[v][m]amix=inputs=2:normalize=0:duration=longest,alimiter=limit=0.97[mix]";

    /// <summary>The voice sample for the chosen AI voice, and a short tag for cache file names.</summary>
    static (string reference, string tag) AiReference(VoiceEffect fx)
    {
        if (fx.AiVoice == "custom")
        {
            if (!File.Exists(fx.AiReference)) throw new InvalidOperationException("The voice sample file was not found. Pick it again in Music & audio > AI voice.");
            var fi = new FileInfo(fx.AiReference);
            return (fx.AiReference, "custom-" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes($"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}")))[..10]);
        }
        return (Engine.DeployVoiceReference(fx.AiVoice), fx.AiVoice);
    }

    /// <summary>Bump when the voice conversion changes, so old saved results are made again.</summary>
    const string AiVersion = "v4";

    static string AiTrackPath(VideoProject pr, string tag) => System.IO.Path.Combine(pr.Cache, "stems", $"vocals-ai-{AiVersion}-{tag}.wav");

    static bool AiTrackReady(VideoProject pr, string path) =>
        File.Exists(path) && new FileInfo(path).Length > 1000 && File.GetLastWriteTimeUtc(path) >= File.GetLastWriteTimeUtc(pr.VocalsPath);

    /// <summary>Runs the AI voice model on one voice file (any rate) and writes a 48 kHz wav.</summary>
    static async Task ConvertVoiceAsync(VideoProject pr, string input, double seconds, string reference, string outPath, IProgress<(double, string)> p, CancellationToken ct, Action<string>? warn)
    {
        var tmp = outPath + ".part.wav";
        var src22 = outPath + ".in22k.wav";
        var ref22 = outPath + ".ref22k.wav";
        var bright = outPath + ".48k.wav";
        try
        {
            // the voice model works at 22050 Hz mono: FFmpeg converts both files first
            await FFmpeg.RunAsync(new[] { "-i", input, "-vn", "-ac", "1", "-ar", "22050", "-c:a", "pcm_s16le", src22 }, seconds, Scale(p, 0, 3), "Preparing the voice", ct);
            await FFmpeg.RunAsync(new[] { "-i", reference, "-vn", "-map", "0:a:0", "-t", "60", "-ac", "1", "-ar", "22050", "-c:a", "pcm_s16le", ref22 }, 60, null, "Preparing the voice sample", ct);
            var args = new List<string> { "voice-convert", "--input", src22, "--reference", ref22, "--out", tmp };
            args.AddRange(Engine.DeviceArgs());
            await Engine.RunAsync(args, Scale(p, 3, 98), ct, warn);
            // the voice model works at 22 kHz: back to 48 kHz with a little more brightness
            await FFmpeg.RunAsync(new[] { "-i", tmp, "-af", "aresample=48000,highshelf=f=5000:g=4,alimiter=limit=0.97", "-c:a", "pcm_s16le", bright }, seconds, Scale(p, 98, 100), "Finishing the voice", ct);
            if (File.Exists(outPath)) File.Delete(outPath);
            File.Move(bright, outPath);
        }
        finally { TryDelete(tmp); TryDelete(src22); TryDelete(ref22); TryDelete(bright); }
    }

    /// <summary>The voice track to use: the separated voice, or that voice changed by the AI voice model (saved).</summary>
    static async Task<string> VoiceTrackAsync(VideoProject pr, IProgress<(double, string)> p, CancellationToken ct, Action<string>? warn)
    {
        var fx = pr.Fx;
        if (!fx.HasAi) return pr.VocalsPath;
        var (reference, tag) = AiReference(fx);
        var outPath = AiTrackPath(pr, tag);
        if (AiTrackReady(pr, outPath)) return outPath;
        await ConvertVoiceAsync(pr, pr.VocalsPath, pr.Info.Duration, reference, outPath, p, ct, warn);
        return outPath;
    }

    /// <summary>
    /// How the sound is made for an export: the original, or voice + music (from the separation) with
    /// the voice effect on the voice only. Without a separation, filters go on the whole sound.
    /// </summary>
    sealed record AudioPlan(List<string> Inputs, string? Filter, bool Reencode);

    static async Task<AudioPlan> PlanAudioAsync(VideoProject pr, bool changeLevels, bool forceStems, IProgress<(double, string)> p, double to, CancellationToken ct, Action<string>? warn)
    {
        var fx = pr.Fx;
        var rubber = fx.HasFilters && await FFmpeg.HasFilterAsync("rubberband", ct);
        var chain = VoiceFx.Chain(fx, rubber);
        var useStems = changeLevels || forceStems || fx.HasAi || (fx.HasFilters && pr.HasStems);
        if (useStems)
        {
            var stemsEnd = fx.HasAi ? to * 0.6 : to;
            await EnsureStemsAsync(pr, Scale(p, 0, stemsEnd), ct, warn);
            var voice = await VoiceTrackAsync(pr, Scale(p, stemsEnd, to), ct, warn);
            var (vl, ml) = changeLevels ? (pr.VoiceLevel, pr.MusicLevel) : (1.0, 1.0);
            return new AudioPlan(new List<string> { "-i", voice, "-i", pr.MusicPath }, MixFilter(pr, chain, vl, ml), true);
        }
        if (chain.Length > 0)
            return new AudioPlan(new List<string>(), $"[0:a:0]{chain}[mix]", true);
        return new AudioPlan(new List<string>(), null, false);
    }

    public static async Task<string> ExportAudioAsync(VideoProject pr, string format, string source, IProgress<(double, string)> p, CancellationToken ct, Action<string>? warn = null)
    {
        var fmt = FFmpeg.AudioFormats.First(f => f.Key == format);
        var suffix = source switch { "voice" => " - voice", "music" => " - music", "mix" => " - new mix", _ => " - audio" };
        if (pr.Fx.Active && source != "music") suffix += " (voice effect)";
        var output = AppPaths.UniqueOutput(pr.Path, suffix, fmt.Ext);
        var args = new List<string>();
        double start = 0;
        switch (source)
        {
            case "music":
                await EnsureStemsAsync(pr, Scale(p, 0, 85), ct, warn);
                start = 85;
                args.AddRange(new[] { "-i", pr.MusicPath });
                break;
            case "voice":
            {
                await EnsureStemsAsync(pr, Scale(p, 0, pr.Fx.HasAi ? 50 : 85), ct, warn);
                var voice = await VoiceTrackAsync(pr, Scale(p, 50, 85), ct, warn);
                start = 85;
                args.AddRange(new[] { "-i", voice });
                var chain = VoiceFx.Chain(pr.Fx, pr.Fx.HasFilters && await FFmpeg.HasFilterAsync("rubberband", ct));
                if (chain.Length > 0) args.AddRange(new[] { "-af", chain });
                break;
            }
            default:   // original or the new mix, with the voice effect
            {
                var plan = await PlanAudioAsync(pr, source == "mix", source == "mix", p, 85, ct, warn);
                start = plan.Inputs.Count > 0 ? 85 : 0;
                args.AddRange(new[] { "-i", pr.Path });
                args.AddRange(plan.Inputs);
                if (plan.Filter != null) args.AddRange(new[] { "-filter_complex", plan.Filter, "-map", "[mix]" });
                else args.AddRange(new[] { "-vn", "-map", "0:a:0" });
                break;
            }
        }
        args.AddRange(FFmpeg.AudioCodecArgs(format));
        args.Add(output);
        await FFmpeg.RunAsync(args, pr.Info.Duration, Scale(p, start, 100), "Saving audio", ct);
        return output;
    }

    /// <summary>
    /// A short piece of the sound with the voice effect and levels, to listen to before exporting.
    /// Only that piece is separated and changed, so it takes seconds, not the whole video
    /// (a saved separation or AI voice for the whole video is used when there is one).
    /// </summary>
    public static async Task<string> PreviewAudioAsync(VideoProject pr, double from, double seconds, IProgress<(double, string)> p, CancellationToken ct, Action<string>? warn = null)
    {
        from = Math.Clamp(from, 0, Math.Max(0, pr.Info.Duration - 1));
        seconds = Math.Min(seconds, Math.Max(1, pr.Info.Duration - from));
        var fx = pr.Fx;
        foreach (var old in Directory.GetFiles(pr.Cache, "preview-*.wav")) TryDelete(old);
        var output = System.IO.Path.Combine(pr.Cache, $"preview-{DateTime.Now.Ticks}.wav");
        var rubber = fx.HasFilters && await FFmpeg.HasFilterAsync("rubberband", ct);
        var chain = VoiceFx.Chain(fx, rubber);
        string Cut(double t) => FFmpeg.Num(t);
        var work = System.IO.Path.Combine(pr.Cache, "preview-work");
        try
        {
            string? voice = null, music = null;
            double vFrom = from;   // where the preview starts inside the voice/music files
            if (fx.HasAi)
            {
                var (reference, tag) = AiReference(fx);
                var full = AiTrackPath(pr, tag);
                if (pr.HasStems && AiTrackReady(pr, full)) { voice = full; music = pr.MusicPath; }
                else
                {
                    Directory.CreateDirectory(work);
                    // 1 s more on each side so the voice model and the split have some context
                    var pad = Math.Min(1.0, from);
                    var len = Math.Min(seconds + pad + 1, pr.Info.Duration - (from - pad));
                    vFrom = pad;
                    string vocals;
                    if (pr.HasStems)
                    {
                        vocals = System.IO.Path.Combine(work, "vocals.wav");
                        music = System.IO.Path.Combine(work, "music.wav");
                        await FFmpeg.RunAsync(new[] { "-ss", Cut(from - pad), "-t", Cut(len), "-i", pr.VocalsPath, "-c:a", "pcm_s16le", vocals }, len, Scale(p, 0, 5), "Cutting the preview", ct);
                        await FFmpeg.RunAsync(new[] { "-ss", Cut(from - pad), "-t", Cut(len), "-i", pr.MusicPath, "-c:a", "pcm_s16le", music }, len, Scale(p, 5, 10), "Cutting the preview", ct);
                    }
                    else
                    {
                        var clip = System.IO.Path.Combine(work, "clip.wav");
                        await FFmpeg.RunAsync(new[] { "-ss", Cut(from - pad), "-t", Cut(len), "-i", pr.Path, "-vn", "-map", "0:a:0", "-ac", "2", "-ar", "44100", "-c:a", "pcm_s16le", clip }, len, Scale(p, 0, 5), "Cutting the preview", ct);
                        var s = AppSettings.Current;
                        var args = new List<string> { "separate", "--input", clip, "--out-dir", work, "--model", s.DemucsModel, "--shifts", "0" };
                        args.AddRange(Engine.DeviceArgs());
                        await Engine.RunAsync(args, Scale(p, 5, 40), ct, warn);
                        vocals = System.IO.Path.Combine(work, "vocals.wav");
                        music = System.IO.Path.Combine(work, "music.wav");
                    }
                    voice = System.IO.Path.Combine(work, "vocals-ai.wav");
                    await ConvertVoiceAsync(pr, vocals, len, reference, voice, Scale(p, 40, 92), ct, warn);
                }
            }
            else if (pr.HasStems) { voice = pr.VocalsPath; music = pr.MusicPath; }

            var args2 = new List<string>();
            if (voice != null && music != null)
            {
                args2.AddRange(new[] { "-ss", Cut(vFrom), "-t", Cut(seconds), "-i", voice, "-ss", Cut(vFrom), "-t", Cut(seconds), "-i", music });
                // inputs 0 and 1 here; MixFilter uses 1 and 2, so add a dummy first input
                args2.InsertRange(0, new[] { "-f", "lavfi", "-t", Cut(seconds), "-i", "anullsrc=r=48000:cl=stereo" });
                args2.AddRange(new[] { "-filter_complex", MixFilter(pr, chain, pr.HasStems ? pr.VoiceLevel : 1, pr.HasStems ? pr.MusicLevel : 1), "-map", "[mix]" });
            }
            else
            {
                args2.AddRange(new[] { "-ss", Cut(from), "-t", Cut(seconds), "-i", pr.Path });
                if (chain.Length > 0) args2.AddRange(new[] { "-filter_complex", $"[0:a:0]{chain}[mix]", "-map", "[mix]" });
                else args2.AddRange(new[] { "-vn", "-map", "0:a:0" });
            }
            args2.AddRange(new[] { "-ac", "2", "-ar", "48000", "-c:a", "pcm_s16le", output });
            await FFmpeg.RunAsync(args2, seconds, Scale(p, 92, 100), "Making the preview", ct);
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
        }
        return output;
    }

    public sealed record VideoExport(bool BurnSubtitles, bool ChangeMusic, bool AddSoftSubtitles, SubtitleStyle Style);

    public static async Task<string> ExportVideoAsync(VideoProject pr, VideoExport opt, IProgress<(double, string)> p, CancellationToken ct, Action<string>? warn = null)
    {
        var s = AppSettings.Current;
        if (!pr.Info.HasVideo) throw new InvalidOperationException("This file has no video picture to export.");
        if ((opt.BurnSubtitles || opt.AddSoftSubtitles) && pr.Cues.Count == 0) throw new InvalidOperationException("There are no subtitles yet. Generate or import them first.");
        var audio = pr.Info.HasAudio ? await PlanAudioAsync(pr, opt.ChangeMusic, opt.ChangeMusic, p, 60, ct, warn) : new AudioPlan(new List<string>(), null, false);
        double start = audio.Inputs.Count > 0 ? 60 : 0;
        var work = System.IO.Path.Combine(pr.Cache, "export");
        Directory.CreateDirectory(work);
        var suffix = opt.BurnSubtitles ? " - subtitled"
            : opt.ChangeMusic && pr.Fx.Active ? " - voice and music changed"
            : opt.ChangeMusic ? " - music changed" : pr.Fx.Active ? " - voice changed" : " - edited";
        var output = AppPaths.UniqueOutput(pr.Path, suffix, ".mp4");

        var args = new List<string> { "-i", pr.Path };
        args.AddRange(audio.Inputs);
        int subInput = 1 + audio.Inputs.Count / 2;
        if (opt.AddSoftSubtitles)
        {
            File.WriteAllText(System.IO.Path.Combine(work, "subs.srt"), SubtitleIO.ToSrt(pr.Cues));
            args.AddRange(new[] { "-i", "subs.srt" });
        }

        var filters = new List<string>();
        if (opt.BurnSubtitles)
        {
            File.WriteAllText(System.IO.Path.Combine(work, "subs.ass"), SubtitleIO.ToAss(pr.Cues, opt.Style, pr.Info.Width, pr.Info.Height));
            // relative file name: the work folder is the current folder, so no Windows path escaping is needed
            // H.264 needs even width and height: pad odd sizes by one pixel instead of cropping
            filters.Add("[0:v]ass=subs.ass,pad=ceil(iw/2)*2:ceil(ih/2)*2[vout]");
        }
        if (audio.Filter != null) filters.Add(audio.Filter);
        if (filters.Count > 0) args.AddRange(new[] { "-filter_complex", string.Join(";", filters) });

        args.AddRange(new[] { "-map", opt.BurnSubtitles ? "[vout]" : "0:v:0" });
        if (audio.Filter != null) args.AddRange(new[] { "-map", "[mix]" });
        else if (pr.Info.HasAudio) args.AddRange(new[] { "-map", "0:a:0" });
        if (opt.AddSoftSubtitles) args.AddRange(new[] { "-map", $"{subInput}:0", "-c:s", "mov_text", "-metadata:s:s:0", "language=eng" });

        if (opt.BurnSubtitles)
        {
            var enc = await FFmpeg.PickEncoderAsync(ct);
            args.AddRange(FFmpeg.EncoderArgs(enc, s.VideoQuality));
            args.AddRange(new[] { "-pix_fmt", "yuv420p" });
            Log.Write("Video encoder: " + enc);
        }
        else args.AddRange(new[] { "-c:v", "copy" });

        if (audio.Reencode) args.AddRange(new[] { "-c:a", "aac", "-b:a", s.AudioBitrate });
        else if (pr.Info.AudioCodec is "aac" or "mp3" or "ac3" or "eac3" or "opus" or "alac") args.AddRange(new[] { "-c:a", "copy" });
        else args.AddRange(new[] { "-c:a", "aac", "-b:a", s.AudioBitrate });   // e.g. PCM or Vorbis cannot go into MP4 as-is
        args.AddRange(new[] { "-movflags", "+faststart", output });
        await FFmpeg.RunAsync(args, pr.Info.Duration, Scale(p, start, 100), opt.BurnSubtitles ? "Exporting video" : "Saving video", ct, work);
        return output;
    }
}
