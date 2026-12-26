using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VideoEditor;

/// <summary>
/// Folders the app uses. Settings and logs always live in %LOCALAPPDATA%\VideoEditor (tiny).
/// The big things (AI engine, models, FFmpeg, cache) live in DataRoot, which the user picks
/// in setup (any drive) and can move later in Settings.
/// </summary>
public static class AppPaths
{
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoEditor");
    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string DataRoot => string.IsNullOrWhiteSpace(AppSettings.Current.DataFolder) ? Root : AppSettings.Current.DataFolder;
    public static string EngineDir => Path.Combine(DataRoot, "engine");
    public static string EngineScript => Path.Combine(EngineDir, "ve_engine.py");
    public static string VenvDir => Path.Combine(EngineDir, "venv");
    public static string EnginePython =>
        Environment.GetEnvironmentVariable("VE_ENGINE_PYTHON") is { Length: > 0 } dev ? dev  // for development / tests
        : OperatingSystem.IsWindows() ? Path.Combine(VenvDir, "Scripts", "python.exe") : Path.Combine(VenvDir, "bin", "python");
    public static string UvExe => Path.Combine(EngineDir, "uv.exe");
    public static string FfmpegDir => Path.Combine(DataRoot, "ffmpeg");
    public static string LogDir => Path.Combine(Root, "logs");

    public static string ModelsDir => string.IsNullOrWhiteSpace(AppSettings.Current.ModelsFolder)
        ? Path.Combine(DataRoot, "models") : AppSettings.Current.ModelsFolder;
    public static string CacheDir => string.IsNullOrWhiteSpace(AppSettings.Current.CacheFolder)
        ? Path.Combine(DataRoot, "cache") : AppSettings.Current.CacheFolder;

    public static string OutputDirFor(string inputVideo)
    {
        var s = AppSettings.Current.OutputFolder;
        var dir = string.IsNullOrWhiteSpace(s) ? Path.GetDirectoryName(inputVideo)! : s;
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>A cache folder that belongs to one video file (same path + size + date = same folder).</summary>
    public static string CacheFor(string video)
    {
        var fi = new FileInfo(video);
        var key = $"{fi.FullName.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..16];
        var dir = Path.Combine(CacheDir, hash);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string UniqueOutput(string inputVideo, string suffix, string ext)
    {
        var dir = OutputDirFor(inputVideo);
        var name = Path.GetFileNameWithoutExtension(inputVideo) + suffix;
        var path = Path.Combine(dir, name + ext);
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(dir, $"{name} ({i}){ext}");
        return path;
    }
}

public sealed class AppSettings
{
    public static AppSettings Current { get; private set; } = new();

    // General
    public string OutputFolder { get; set; } = "";
    public string CacheFolder { get; set; } = "";
    public string ModelsFolder { get; set; } = "";
    public string DataFolder { get; set; } = "";          // engine + models + FFmpeg + cache; "" = %LOCALAPPDATA%\VideoEditor
    public bool DataFolderChosen { get; set; }            // the user has seen the location choice
    public bool AllowModelDownloads { get; set; } = true; // false = never go online for models
    public string LastSeenVersion { get; set; } = "";     // "What's new" opens once after an update
    public bool OpenFolderWhenDone { get; set; } = true;
    public int[] WindowBounds { get; set; } = Array.Empty<int>();   // x, y, w, h
    public bool WindowMaximized { get; set; }
    public int RightPanelWidth { get; set; } = 520;
    public List<string> RecentFiles { get; set; } = new();

    // AI processing
    public string Device { get; set; } = "auto";          // auto | cuda | directml | cpu
    public int CpuThreads { get; set; } = 0;              // 0 = all
    public string WhisperModel { get; set; } = "small.en";
    public string WhisperCompute { get; set; } = "auto";
    public int BeamSize { get; set; } = 5;
    public string SpeechLanguage { get; set; } = "en";           // code or "auto"
    public string SubtitleLanguage { get; set; } = "same";       // "same", a code, or "roman-ur"
    public string WhisperModelOther { get; set; } = "large-v3-turbo"; // used when the speech is not English
    public string TranslationModel { get; set; } = "m2m100_418M";
    public bool CleanVoiceBeforeSubtitles { get; set; } = false;
    public string SpellingHints { get; set; } = "";
    public string DemucsModel { get; set; } = "htdemucs";
    public int DemucsShifts { get; set; } = 1;
    public bool FallbackToCpu { get; set; } = true;

    // Engine install
    public string EngineFlavor { get; set; } = "";        // cuda | directml | cpu (what is installed)
    public string FfmpegPath { get; set; } = "";

    // Export
    public string VideoEncoder { get; set; } = "auto";    // auto | libx264 | h264_nvenc | h264_amf | h264_qsv
    public int VideoQuality { get; set; } = 20;           // CRF-like, lower = better
    public string AudioBitrate { get; set; } = "192k";

    // Subtitles
    public int MaxCharsPerLine { get; set; } = 32;
    public int MaxLines { get; set; } = 2;
    public int ReelWordsPerCaption { get; set; } = 3;
    public SubtitleStyle Style { get; set; } = SubtitleStyle.Presets()[1];

    // Last benchmark (shown in Settings)
    public string LastBenchmark { get; set; } = "";

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static void Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), Json) ?? new();
        }
        catch { Current = new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(AppPaths.Root);
        var tmp = AppPaths.SettingsFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, AppPaths.SettingsFile, true);
    }

    public void AddRecent(string path)
    {
        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > 10) RecentFiles.RemoveRange(10, RecentFiles.Count - 10);
        Save();
    }
}

/// <summary>Runs a command line program, streams its output line by line and can be cancelled.</summary>
public static class ProcessRunner
{
    public sealed record Result(int ExitCode, string StdOut, string StdErr);

    public static async Task<Result> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct,
        Action<string>? onStdout = null, Action<string>? onStderr = null, string? workDir = null,
        IDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (workDir != null) psi.WorkingDirectory = workDir;
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var so = new StringBuilder();
        var se = new StringBuilder();
        var doneOut = new TaskCompletionSource();
        var doneErr = new TaskCompletionSource();
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) { doneOut.TrySetResult(); return; }
            lock (so) { if (so.Length < 4_000_000) so.AppendLine(e.Data); }
            onStdout?.Invoke(e.Data);
        };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) { doneErr.TrySetResult(); return; }
            lock (se) { if (se.Length < 200_000) se.AppendLine(e.Data); else { se.Remove(0, 50_000); se.AppendLine(e.Data); } }
            onStderr?.Invoke(e.Data);
        };
        Log.Write($"> {exe} {string.Join(' ', psi.ArgumentList.Select(Quote))}");
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using (ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch { } }))
        {
            await p.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAny(Task.WhenAll(doneOut.Task, doneErr.Task), Task.Delay(3000));
        }
        ct.ThrowIfCancellationRequested();
        return new Result(p.ExitCode, so.ToString(), se.ToString());
    }

    public static string Quote(string a) => a.Contains(' ') || a.Length == 0 ? $"\"{a}\"" : a;
}

public static class Log
{
    public static event Action<string>? Line;
    static readonly object Gate = new();

    public static void Write(string msg)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {msg}";
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.LogDir);
                File.AppendAllText(Path.Combine(AppPaths.LogDir, $"log-{DateTime.Now:yyyy-MM-dd}.txt"), line + Environment.NewLine);
            }
        }
        catch { }
        Line?.Invoke(line);
    }
}

public static class Fmt
{
    public static string Bytes(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):0.0} GB" : b >= 1L << 20 ? $"{b / (double)(1L << 20):0} MB" : $"{Math.Max(0, b) / 1024.0:0} KB";
    public static string Mb(double mb) => mb >= 1024 ? $"{mb / 1024:0.0} GB" : $"{mb:0} MB";

    public static string Time(double sec, bool ms = false)
    {
        if (double.IsNaN(sec) || sec < 0) sec = 0;
        var t = TimeSpan.FromSeconds(sec);
        var s = t.Hours > 0 ? $"{t.Hours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        return ms ? s + "." + t.Milliseconds.ToString("000") : s;
    }

    public static bool TryParseTime(string s, out double sec)
    {
        sec = 0;
        s = s.Trim().Replace(',', '.');
        var parts = s.Split(':');
        try
        {
            double total = 0;
            foreach (var p in parts) total = total * 60 + double.Parse(p, CultureInfo.InvariantCulture);
            sec = total;
            return true;
        }
        catch { return false; }
    }

    public static string Inv(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);
}
