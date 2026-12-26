using System.Drawing;
using VideoEditor;

// Logic tests for the Video Editor. Usage:
//   dotnet run -- [video.mp4]          unit checks, plus the full pipeline on the video if given
// Needs ffmpeg on PATH (or FFMPEG env var) and, for the pipeline, VE_ENGINE_PYTHON pointing at a
// Python with the engine packages (faster-whisper, demucs, soundfile).

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + what);
    if (!ok) failures++;
}

Console.WriteLine("Unit checks");
var cues = new List<Cue>
{
    new() { Start = 0.5, End = 2.25, Text = "Hello there", Words = { new() { Start = 0.5, End = 1.0, Text = "Hello" }, new() { Start = 1.1, End = 2.2, Text = " there" } } },
    new() { Start = 3661.007, End = 3662.5, Text = "Line one\nline two" },
};
var srt = SubtitleIO.ToSrt(cues);
Check(srt.Contains("00:00:00,500 --> 00:00:02,250"), "SRT time format");
Check(srt.Contains("01:01:01,007 --> 01:01:02,500"), "SRT hours and milliseconds");
var back = SubtitleIO.Parse(srt);
Check(back.Count == 2 && back[1].Text == "Line one\nline two" && Math.Abs(back[1].Start - 3661.007) < 0.001, "SRT read back");
var vtt = SubtitleIO.ToVtt(cues);
Check(vtt.StartsWith("WEBVTT") && SubtitleIO.Parse(vtt).Count == 2, "VTT write and read");
Check(SubtitleIO.Parse("1\n00:00:01.5 --> 00:00:02.000\n<i>hi</i>\n").FirstOrDefault()?.Text == "hi", "VTT short times and tags");
Check(cues[0].WordsMatchText, "word timing matches text");
var edited = cues[0].Clone(); edited.Text = "Hello world";
Check(!edited.WordsMatchText, "edited text drops karaoke words");
var style = SubtitleStyle.Presets()[1];
var ass = SubtitleIO.ToAss(cues, style, 1080, 1920);
Check(ass.Contains("PlayResY: 1920") && ass.Contains("{\\k50}HELLO"), "ASS karaoke tags and uppercase");
Check(ass.Contains("Line one\\Nline two".ToUpperInvariant()), "ASS line breaks");
var wrapped = Captioner.Wrap("this is a fairly long subtitle line that needs wrapping", 32, 2);
Check(wrapped.Split('\n').Length == 2 && wrapped.Split('\n').All(l => l.Length <= 32), "wrap into 2 lines of max 32 chars: " + wrapped.Replace("\n", " | "));
var w2 = Captioner.Wrap("Almost. I just need to add subtitles and make the music quieter.", 32, 2);
Check(w2.Split('\n').Length == 2, "63 chars fit in 2 balanced lines: " + w2.Replace("\n", " | "));
Fmt.TryParseTime("1:02.5", out var t1);
Fmt.TryParseTime("0:01:02,500", out var t2);
Check(Math.Abs(t1 - 62.5) < 1e-9 && Math.Abs(t2 - 62.5) < 1e-9, "parse edited times");
var (a, b) = Captioner.Split(cues[0]);
Check(a.Text == "Hello" && b.Text == "there" && a.Start == 0.5 && b.End == 2.25, "split at word");
var m = Captioner.Merge(a, b);
Check(m.Text == "Hello there" && m.Start == 0.5 && m.End == 2.25, "merge");
var ls = new AppSettings { SpeechLanguage = "en", SubtitleLanguage = "same", WhisperModel = "small.en", WhisperModelOther = "large-v3-turbo" };
var plan = Workflows.PlanLanguages(ls);
Check(plan is { Model: "small.en", Task: "transcribe", Translate: false }, "plan: English to English");
ls.SpeechLanguage = "ur"; ls.SubtitleLanguage = "en"; plan = Workflows.PlanLanguages(ls);
Check(plan is { Model: "large-v3-turbo", Task: "transcribe", Translate: true }, "plan: Urdu to English with turbo uses the translator");
ls.WhisperModelOther = "medium"; plan = Workflows.PlanLanguages(ls);
Check(plan is { Model: "medium", Task: "translate", Translate: false }, "plan: Urdu to English with medium uses Whisper translate");
ls.SpeechLanguage = "auto"; ls.SubtitleLanguage = "roman-ur"; plan = Workflows.PlanLanguages(ls);
Check(plan.Devanagari && plan.Translate, "plan: Roman Urdu writes Devanagari first");
ls.SpeechLanguage = "en"; ls.SubtitleLanguage = "ar"; ls.WhisperModel = "base.en"; plan = Workflows.PlanLanguages(ls);
Check(plan is { Model: "base.en", Translate: true }, "plan: English to Arabic");
var fxNone = new VoiceEffect();
Check(!fxNone.Active && VoiceFx.Chain(fxNone, false) == "", "no voice effect = no filter");
Check(VoiceFx.Pitch(12, false).Contains("asetrate=96000") && VoiceFx.Pitch(12, false).Contains("atempo=0.5"), "pitch +12 without rubberband: " + VoiceFx.Pitch(12, false));
Check(VoiceFx.Pitch(-12, true) == "rubberband=pitch=0.5:pitchq=quality", "pitch -12 with rubberband");
Check(!new VoiceEffect("custom", 0).HasFilters && new VoiceEffect("custom", 3).HasFilters, "custom pitch 0 is no effect");
Check(new VoiceEffect("none", 0, false, "woman1").HasAi && new VoiceEffect("deep", 0, true).Describe() == "clean voice + Deep voice", "effect description");

var c = ColorTranslator.FromHtml("#FDE047");
Check(c.R == 0xFD, "colour parsing");

Console.WriteLine("\nStorage checks");
Check(DataLocation.ReplaceIgnoreCase("home = C:\\Users\\A\\AppData\\Local\\VideoEditor\\engine\\python", "c:\\users\\a\\appdata\\local\\videoeditor\\engine", "D:\\VideoEditor\\engine")
      == "home = D:\\VideoEditor\\engine\\python", "venv path rewrite ignores case");
Check(Fmt.Bytes(5L << 30) == "5.0 GB" && Fmt.Mb(1850) == "1.8 GB", "size text");
Check(ModelCatalog.TotalMb > 15000 && ModelCatalog.Mb("small.en") == 464, "model catalog sizes");
foreach (var copy in new[] { false, true })
{
    var tmp = Path.Combine(Path.GetTempPath(), "ve-move-" + Guid.NewGuid().ToString("N")[..6]);
    var srcDir = Path.Combine(tmp, "a"); var dstDir = Path.Combine(tmp, "b");
    Directory.CreateDirectory(Path.Combine(srcDir, "engine", "venv"));
    File.WriteAllText(Path.Combine(srcDir, "engine", "venv", "pyvenv.cfg"), $"home = {Path.Combine(srcDir, "engine", "python", "cpython-3.11")}\nversion_info = 3.11.9\n");
    Directory.CreateDirectory(Path.Combine(srcDir, "ffmpeg")); File.WriteAllBytes(Path.Combine(srcDir, "ffmpeg", "ffmpeg.exe"), new byte[3_000_000]);
    Directory.CreateDirectory(Path.Combine(srcDir, "models", "hf")); File.WriteAllText(Path.Combine(srcDir, "models", "hf", "m.bin"), "model");
    var st = AppSettings.Current;
    var (oldData, oldModels, oldCache, oldFf) = (st.DataFolder, st.ModelsFolder, st.CacheFolder, st.FfmpegPath);
    st.DataFolder = srcDir; st.ModelsFolder = ""; st.CacheFolder = ""; st.FfmpegPath = Path.Combine(srcDir, "ffmpeg", "ffmpeg.exe");
    var reports = 0;
    await DataLocation.MoveAsync(dstDir, new Progress<(double, string)>(_ => reports++), default, forceCopy: copy);
    var cfg = File.ReadAllText(Path.Combine(dstDir, "engine", "venv", "pyvenv.cfg"));
    Check(st.DataFolder == dstDir && File.Exists(Path.Combine(dstDir, "models", "hf", "m.bin")) && new FileInfo(Path.Combine(dstDir, "ffmpeg", "ffmpeg.exe")).Length == 3_000_000
          && !Directory.Exists(Path.Combine(srcDir, "engine")) && cfg.Contains(Path.Combine(dstDir, "engine", "python")) && st.FfmpegPath == Path.Combine(dstDir, "ffmpeg", "ffmpeg.exe"),
          $"move engine+models+ffmpeg to another folder ({(copy ? "copy, other drive" : "rename, same drive")})");
    // srcDir full target folder is refused and nothing changes
    Directory.CreateDirectory(Path.Combine(srcDir, "engine")); File.WriteAllText(Path.Combine(srcDir, "engine", "x"), "x");
    var refused = false;
    try { await DataLocation.MoveAsync(srcDir, new Progress<(double, string)>(_ => { }), default, forceCopy: copy); } catch (InvalidOperationException) { refused = true; }
    Check(refused && st.DataFolder == dstDir, "move into a folder that already has files is refused");
    (st.DataFolder, st.ModelsFolder, st.CacheFolder, st.FfmpegPath) = (oldData, oldModels, oldCache, oldFf);
    st.Save();
    Directory.Delete(tmp, true);
}

{
    // moved engine: uv's launcher has the old path built in; the CPython launcher reads pyvenv.cfg
    var eng = Path.Combine(Path.GetTempPath(), "ve-reloc-" + Guid.NewGuid().ToString("N")[..6], "engine");
    var real = Path.Combine(eng, "python", "cpython-3.11.18-windows-x86_64-none");
    Directory.CreateDirectory(Path.Combine(real, "Lib", "venv", "scripts", "nt"));
    File.WriteAllBytes(Path.Combine(real, "python.exe"), new byte[10]);
    File.WriteAllBytes(Path.Combine(real, "Lib", "venv", "scripts", "nt", "python.exe"), new byte[262]);
    File.WriteAllBytes(Path.Combine(real, "Lib", "venv", "scripts", "nt", "pythonw.exe"), new byte[250]);
    Directory.CreateDirectory(Path.Combine(eng, "python", "cpython-3.11-windows-x86_64-none"));
    File.WriteAllBytes(Path.Combine(eng, "python", "cpython-3.11-windows-x86_64-none", "python.exe"), new byte[10]);
    Directory.CreateDirectory(Path.Combine(eng, "venv", "Scripts"));
    File.WriteAllText(Path.Combine(eng, "venv", "pyvenv.cfg"), "home = C:\\old\\engine\\python\\cpython-3.11-windows-x86_64-none\nuv = 0.14.0\n");
    File.WriteAllBytes(Path.Combine(eng, "venv", "Scripts", "python.exe"), new byte[46]);
    var changed = Engine.MakeVenvRelocatable(Path.Combine(eng, "venv"), eng);
    var cfgText = File.ReadAllText(Path.Combine(eng, "venv", "pyvenv.cfg"));
    Check(changed && cfgText.Contains("home = " + real) && cfgText.Contains("uv = 0.14.0")
          && new FileInfo(Path.Combine(eng, "venv", "Scripts", "python.exe")).Length == 262
          && File.Exists(Path.Combine(eng, "venv", "Scripts", "pythonw.exe")), "moved engine gets a launcher that follows pyvenv.cfg");
    Check(!Engine.MakeVenvRelocatable(Path.Combine(eng, "venv"), eng), "launcher fix is done only once");
    Directory.Delete(Path.GetDirectoryName(eng)!, true);
}

if (Environment.GetEnvironmentVariable("VE_ENGINE_PYTHON") is { Length: > 0 })
{
    Console.WriteLine("\nModel store checks");
    var st = AppSettings.Current;
    var oldModels = st.ModelsFolder;
    st.ModelsFolder = Environment.GetEnvironmentVariable("VE_MODELS") ?? "/tmp/vemodels";
    var list = await ModelStore.ListAsync(default);
    Check(list.Count == ModelCatalog.All.Length && list.Any(m => m.Installed), $"model list: {list.Count(m => m.Installed)} of {list.Count} downloaded");
    Check(list.All(m => ModelCatalog.Mb(m.Name) == m.SizeMb), "engine and app agree on model sizes");
    // offline mode with a missing model must say so plainly (and not go online)
    var empty = Path.Combine(Path.GetTempPath(), "ve-empty-models");
    Directory.CreateDirectory(empty);
    st.ModelsFolder = empty;
    st.AllowModelDownloads = false;
    if (FFmpeg.FindFfmpeg() == null) st.FfmpegPath = Environment.GetEnvironmentVariable("FFMPEG") ?? "/usr/local/bin/ffmpeg";
    var wav = Path.Combine(Path.GetTempPath(), "ve-silence.wav");
    await ProcessRunner.RunAsync(FFmpeg.Exe, new[] { "-y", "-v", "error", "-f", "lavfi", "-i", "anullsrc=r=16000:cl=mono", "-t", "1", wav }, default);
    var missing = false;
    try { await Engine.RunAsync(new[] { "transcribe", "--input", wav, "--model", "tiny.en" }.Concat(Engine.DeviceArgs()), null, default); }
    catch (ModelMissingException ex) { missing = ex.Message.Contains("not downloaded"); }
    Check(missing, "offline mode: a missing model gives a clear message");
    st.AllowModelDownloads = true;
    st.ModelsFolder = oldModels;
}

var video = args.FirstOrDefault();
if (video != null)
{
    Console.WriteLine("\nPipeline on " + video);
    var s = AppSettings.Current;
    s.FfmpegPath = Environment.GetEnvironmentVariable("FFMPEG") ?? "/usr/local/bin/ffmpeg";
    s.ModelsFolder = Environment.GetEnvironmentVariable("VE_MODELS") ?? "/tmp/vemodels";
    s.CacheFolder = "/tmp/ve-cache";
    s.OutputFolder = "/tmp/ve-out";
    s.WhisperModel = "base.en";
    s.Device = "auto";
    var p = new Progress<(double, string)>(x => Console.Write($"\r    {x.Item1,5:0.0}%  {x.Item2,-90}"));
    var info = await FFmpeg.ProbeAsync(video, default);
    Console.WriteLine($"    probe: {info.Width}x{info.Height} {info.Duration:0.0}s audio={info.AudioCodec} video={info.VideoCodec}");
    var pr = new VideoProject(video, info);

    await Workflows.GenerateSubtitlesAsync(pr, style, p, default);
    Console.WriteLine();
    Check(pr.Segments.Count > 0 && pr.Cues.Count > 0, $"subtitles generated: {pr.Segments.Count} segments -> {pr.Cues.Count} reel captions");
    foreach (var q in pr.Cues.Take(6)) Console.WriteLine($"      {Fmt.Time(q.Start, true)}  {q.Text}");
    Check(pr.Cues.All(q => q.Text.Split(' ').Length <= s.ReelWordsPerCaption), "reel captions have <= 3 words");

    s.CleanVoiceBeforeSubtitles = true;
    await Workflows.GenerateSubtitlesAsync(pr, SubtitleStyle.Presets()[0], p, default);
    Console.WriteLine();
    Check(pr.HasStems && pr.Cues.Count > 0, $"clean-voice subtitles (Demucs first): {pr.Cues.Count} cues");
    foreach (var q in pr.Cues) Console.WriteLine($"      {Fmt.Time(q.Start, true)}  {q.Text.Replace("\n", " | ")}");

    var mp3 = await Workflows.ExportAudioAsync(pr, "mp3", "voice", p, default);
    Console.WriteLine();
    Check(File.Exists(mp3) && new FileInfo(mp3).Length > 10_000, "voice-only mp3: " + mp3);
    var orig = await Workflows.ExportAudioAsync(pr, "wav", "original", p, default);
    Console.WriteLine();
    Check(File.Exists(orig), "original wav: " + orig);

    // every voice filter, with and without rubberband, on the real sound
    async Task<double> Dur(string f) => (await FFmpeg.ProbeAsync(f, default)).Duration;
    foreach (var rb in new[] { false, true })
        foreach (var fp in VoiceFx.Presets.Where(x => x.Id != "none"))
        {
            var chain = VoiceFx.Chain(new VoiceEffect(fp.Id, fp.Id == "custom" ? 5 : 0, true), rb);
            var outF = $"/tmp/ve-out/fx-{fp.Id}-{(rb ? "rb" : "plain")}.wav";
            try
            {
                await FFmpeg.RunAsync(new[] { "-y", "-i", pr.VocalsPath, "-af", chain, outF }, info.Duration, null, "fx", default);
                var d = await Dur(outF);
                Check(Math.Abs(d - info.Duration) < 0.5, $"filter {fp.Id} ({(rb ? "rubberband" : "asetrate")}) keeps the length: {d:0.00}s");
            }
            catch (Exception ex) { Check(false, $"filter {fp.Id} ({(rb ? "rubberband" : "asetrate")}): {ex.Message}"); }
        }
    foreach (var mo in VoiceFx.Moods.Where(x => x.Id != "none"))
    {
        var outF = $"/tmp/ve-out/mood-{mo.Id}.wav";
        try
        {
            await FFmpeg.RunAsync(new[] { "-y", "-i", pr.VocalsPath, "-af", VoiceFx.Chain(new VoiceEffect("deep", 0, false, "", "", mo.Id), false), outF }, info.Duration, null, "mood", default);
            Check(Math.Abs(await Dur(outF) - info.Duration) < 0.5, $"mood {mo.Id} keeps the length");
        }
        catch (Exception ex) { Check(false, $"mood {mo.Id}: {ex.Message}"); }
    }
    foreach (var av in AiVoices.All.Where(v => v.Id != "custom"))
        Check(File.Exists(Engine.DeployVoiceReference(av.Id)), "built-in voice sample " + av.Id);
    pr.Fx = new VoiceEffect("woman", 0, true);
    var fxWav = await Workflows.ExportAudioAsync(pr, "wav", "original", p, default);
    Console.WriteLine();
    Check(fxWav.Contains("(voice effect)") && Math.Abs(await Dur(fxWav) - info.Duration) < 0.5, "original sound with the woman filter on the voice only: " + fxWav);
    var noStems = new VideoProject(video, info) { Fx = new VoiceEffect("robot") };
    var robotWav = await Workflows.ExportAudioAsync(noStems, "mp3", "original", p, default);
    Console.WriteLine();
    Check(File.Exists(robotWav), "robot filter works without separation too: " + robotWav);

    // preview before any full conversion: only the 12 s piece is separated and changed
    var fresh = new VideoProject(video, info) { Fx = new VoiceEffect("deep", 0, false, "man2") };
    foreach (var f in Directory.GetFiles(System.IO.Path.Combine(fresh.Cache, "stems"), "vocals-ai-*")) File.Delete(f);
    var swp = System.Diagnostics.Stopwatch.StartNew();
    var quick = await Workflows.PreviewAudioAsync(fresh, 2, 6, p, default);
    Console.WriteLine();
    Check(File.Exists(quick) && Math.Abs(await Dur(quick) - 6) < 0.3 && Directory.GetFiles(System.IO.Path.Combine(fresh.Cache, "stems"), "vocals-ai-*").Length == 0,
        $"AI preview changes only its 6 s piece ({swp.Elapsed.TotalSeconds:0.0}s), whole-video voice not made");
    File.Copy(video, "/tmp/ve-out/nostems.mp4", true);
    var tmpNoStems = new VideoProject("/tmp/ve-out/nostems.mp4", await FFmpeg.ProbeAsync("/tmp/ve-out/nostems.mp4", default)) { Fx = new VoiceEffect("none", 0, true, "woman2") };
    swp.Restart();
    var quick2 = await Workflows.PreviewAudioAsync(tmpNoStems, 4, 8, p, default);
    Console.WriteLine();
    Check(File.Exists(quick2) && Math.Abs(await Dur(quick2) - 8) < 0.3 && !tmpNoStems.HasStems, $"AI preview without a separation splits only the 8 s piece ({swp.Elapsed.TotalSeconds:0.0}s)");

    pr.Fx = new VoiceEffect("none", 0, false, "woman1");
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var aiWav = await Workflows.ExportAudioAsync(pr, "wav", "voice", p, default);
    Console.WriteLine();
    Check(File.Exists(aiWav) && Math.Abs(await Dur(aiWav) - info.Duration) < 0.5, $"AI voice woman1 (voice only) in {sw.Elapsed.TotalSeconds:0}s: {aiWav}");
    sw.Restart();
    var prev = await Workflows.PreviewAudioAsync(pr, 3, 12, p, default);
    Console.WriteLine();
    Check(File.Exists(prev) && Math.Abs(await Dur(prev) - Math.Min(12, info.Duration - 3)) < 0.3 && sw.Elapsed.TotalSeconds < 20, $"12 s preview reuses the AI voice ({sw.Elapsed.TotalSeconds:0.0}s): {prev}");
    pr.Fx = new VoiceEffect("none", 0, false, "custom", System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "../../../../../engine/voices/man1.flac")));
    var customWav = await Workflows.ExportAudioAsync(pr, "mp3", "mix", p, default);
    Console.WriteLine();
    Check(File.Exists(customWav), "AI voice copied from my own file (new mix): " + customWav);
    pr.Fx = new VoiceEffect("none", 0, false, "man1");
    var aiVideo = await Workflows.ExportVideoAsync(pr, new Workflows.VideoExport(false, false, false, style), p, default);
    Console.WriteLine();
    Check(aiVideo.Contains("voice changed") && (await FFmpeg.ProbeAsync(aiVideo, default)).HasAudio, "export video with only the AI voice: " + aiVideo);
    pr.Fx = new VoiceEffect();

    pr.RebuildCues(style);
    pr.MusicLevel = 0.1;
    var outVideo = await Workflows.ExportVideoAsync(pr, new Workflows.VideoExport(true, true, true, style), p, default);
    Console.WriteLine();
    var outInfo = await FFmpeg.ProbeAsync(outVideo, default);
    Check(File.Exists(outVideo) && Math.Abs(outInfo.Duration - info.Duration) < 0.5 && outInfo.HasAudio, $"export burned + music 10% + subtitle track: {outVideo}");
    var copyOnly = await Workflows.ExportVideoAsync(pr, new Workflows.VideoExport(false, true, false, style), p, default);
    Console.WriteLine();
    Check(File.Exists(copyOnly), "export music change only (video copied): " + copyOnly);
}

var other = args.Skip(1).FirstOrDefault();
if (other != null)
{
    Console.WriteLine("\nOther languages on " + other);
    var s = AppSettings.Current;
    s.CleanVoiceBeforeSubtitles = false;
    s.SpeechLanguage = "auto";
    s.WhisperModelOther = "large-v3-turbo";
    var p = new Progress<(double, string)>(x => Console.Write($"\r    {x.Item1,5:0.0}%  {x.Item2,-90}"));
    var info = await FFmpeg.ProbeAsync(other, default);
    var pr = new VideoProject(other, info);
    foreach (var target in new[] { "same", "roman-ur", "en", "ur" })
    {
        s.SubtitleLanguage = target;
        await Workflows.GenerateSubtitlesAsync(pr, SubtitleStyle.Presets()[0], p, default);
        Console.WriteLine();
        Check(pr.Cues.Count > 0, $"auto speech -> {target}: {pr.Cues.Count} cues");
        foreach (var q in pr.Cues) Console.WriteLine($"      {Fmt.Time(q.Start, true)}  {q.Text.Replace("\n", " | ")}");
    }
    var ur = await Workflows.ExportVideoAsync(pr, new Workflows.VideoExport(true, false, false, SubtitleStyle.Presets()[2]), p, default);
    Console.WriteLine();
    Check(File.Exists(ur), "Urdu subtitles burned: " + ur);
}

Console.WriteLine(failures == 0 ? "\nALL PASSED" : $"\n{failures} FAILED");
return failures == 0 ? 0 : 1;
