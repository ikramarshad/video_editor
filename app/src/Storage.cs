using System.Text.Json;

namespace VideoEditor;

/// <summary>Plain names for model ids (the id is still shown in tooltips and logs).</summary>
public static class ModelNames
{
    public static string Friendly(string id) => id switch
    {
        "tiny.en" => "Tiny (English)",
        "base.en" => "Base (English)",
        "small.en" => "Small (English)",
        "medium.en" => "Medium (English)",
        "tiny" => "Tiny (all languages)",
        "base" => "Base (all languages)",
        "small" => "Small (all languages)",
        "medium" => "Medium (all languages)",
        "large-v3-turbo" => "Large Turbo (all languages)",
        "large-v3" => "Large (all languages)",
        "distil-large-v3" => "Distil Large (English)",
        "m2m100_418M" => "Translator, standard",
        "m2m100_1.2B" => "Translator, large",
        "htdemucs" => "Voice split, standard",
        "htdemucs_ft" => "Voice split, fine-tuned",
        "mdx_extra" => "Voice split, MDX",
        "openvoice_v2" => "AI voice changer",
        _ => id,
    };

    public static string Kind(string kind) => kind switch
    {
        "whisper" => "Subtitles",
        "translation" => "Translation",
        "demucs" => "Voice / music",
        "voice" => "Voice changer",
        _ => kind,
    };
}

/// <summary>Whisper model choices with short plain names for the combo boxes.</summary>
public static class ModelChoices
{
    public static Choice Short(string id) => new(id, id switch
    {
        "tiny.en" => "Tiny (fastest)",
        "base.en" => "Base (fast)",
        "small.en" => "Small (good)",
        "medium.en" => "Medium (most accurate)",
        "distil-large-v3" => "Distil Large",
        "small" => "Small (fast, rough)",
        "medium" => "Medium",
        "large-v3-turbo" => "Large Turbo (recommended)",
        "large-v3" => "Large (slow, most accurate)",
        _ => ModelNames.Friendly(id),
    });
}

/// <summary>A value shown in a combo box with a friendly text.</summary>
public sealed record Choice(string Value, string Text)
{
    public override string ToString() => Text;
}

public sealed record ModelEntry(string Kind, string Name, int SizeMb, string Use, bool Installed, bool Partial,
    List<string> Paths, int OnDiskMb)
{
    public string Title => ModelNames.Friendly(Name);
}

/// <summary>Download sizes in MB (same list as the engine's MODEL_CATALOG), for estimates before the engine exists.</summary>
public static class ModelCatalog
{
    public static readonly (string Kind, string Name, int Mb)[] All =
    {
        ("whisper", "tiny.en", 74), ("whisper", "base.en", 141), ("whisper", "small.en", 464), ("whisper", "medium.en", 1460),
        ("whisper", "tiny", 75), ("whisper", "base", 141), ("whisper", "small", 464), ("whisper", "medium", 1460),
        ("whisper", "large-v3-turbo", 1547), ("whisper", "large-v3", 2948), ("whisper", "distil-large-v3", 1446),
        ("translation", "m2m100_418M", 1850), ("translation", "m2m100_1.2B", 4735),
        ("demucs", "htdemucs", 80), ("demucs", "htdemucs_ft", 321), ("demucs", "mdx_extra", 638),
        ("voice", "openvoice_v2", 125),
    };

    public static int Mb(string name) => All.FirstOrDefault(m => m.Name == name).Mb;
    public static int TotalMb => All.Sum(m => m.Mb);
    public static int InUseMb => ModelStore.InUse().Sum(Mb);
}

/// <summary>Lists, downloads and deletes AI models (through the engine, which knows the file layout).</summary>
public static class ModelStore
{
    public static async Task<List<ModelEntry>> ListAsync(CancellationToken ct)
    {
        var res = await Engine.RunAsync(new[] { "models", "--model-dir", AppPaths.ModelsDir }, null, ct);
        var list = new List<ModelEntry>();
        foreach (var m in res.GetProperty("models").EnumerateArray())
            list.Add(new ModelEntry(
                m.GetProperty("kind").GetString()!, m.GetProperty("name").GetString()!,
                m.GetProperty("size_mb").GetInt32(), m.GetProperty("use").GetString() ?? "",
                m.GetProperty("installed").GetBoolean(), m.GetProperty("partial").GetBoolean(),
                m.GetProperty("paths").EnumerateArray().Select(p => p.GetString()!).ToList(),
                m.GetProperty("size_on_disk_mb").GetInt32()));
        return list;
    }

    /// <summary>The models the current settings use (English, other languages, translator, voice split).</summary>
    public static HashSet<string> InUse()
    {
        var s = AppSettings.Current;
        return new HashSet<string> { s.WhisperModel, s.WhisperModelOther, s.TranslationModel, s.DemucsModel };
    }

    /// <summary>Downloads the models one by one. Half-finished files are resumed, each model is checked when done.</summary>
    public static async Task DownloadAsync(IReadOnlyList<ModelEntry> models, IProgress<(double, string)> p, CancellationToken ct)
    {
        double total = Math.Max(1, models.Sum(m => (double)m.SizeMb)), done = 0;
        for (int i = 0; i < models.Count; i++)
        {
            var m = models[i];
            var from = done;
            var label = models.Count > 1 ? $"({i + 1} of {models.Count}) " : "";
            var prog = new Progress<(double, string)>(x =>
                p.Report((100.0 * (from + m.SizeMb * x.Item1 / 100.0) / total, label + x.Item2.Replace(m.Name, m.Title))));
            p.Report((100.0 * from / total, $"{label}Downloading {m.Title}"));
            await Engine.RunAsync(new[] { "download", "--kind", m.Kind, "--name", m.Name, "--model-dir", AppPaths.ModelsDir }, prog, ct);
            done += m.SizeMb;
        }
        p.Report((100, models.Count == 1 ? $"{models[0].Title} is ready" : "All models are ready"));
    }

    public static void Delete(ModelEntry m)
    {
        foreach (var path in m.Paths)
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else if (File.Exists(path)) File.Delete(path);
        }
    }
}

/// <summary>Where the big files go (engine, models, FFmpeg, cache): drive choice, free space, moving.</summary>
public static class DataLocation
{
    public sealed record DriveChoice(string Root, long Free, long Total, string Name)
    {
        public override string ToString() =>
            $"{Root.TrimEnd('\\')}  {Name}   {Fmt.Bytes(Free)} free of {Fmt.Bytes(Total)}";
    }

    /// <summary>Installed sizes in MB (download caches are deleted after installing).</summary>
    public static int EngineMb(string flavor) => flavor switch { "cuda" => 5200, "directml" => 1700, _ => 1300 };
    /// <summary>Extra room needed only while installing (the downloaded packages).</summary>
    public static int EngineInstallExtraMb(string flavor) => flavor switch { "cuda" => 2600, "directml" => 500, _ => 400 };
    public const int FfmpegMb = 200;

    public static List<DriveChoice> Drives()
    {
        var list = new List<DriveChoice>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                var name = string.IsNullOrWhiteSpace(d.VolumeLabel) ? (IsSystemDrive(d.RootDirectory.FullName) ? "(Windows)" : "") : d.VolumeLabel;
                if (IsSystemDrive(d.RootDirectory.FullName) && !name.Contains("Windows")) name += " (Windows)";
                list.Add(new DriveChoice(d.RootDirectory.FullName, d.AvailableFreeSpace, d.TotalSize, name.Trim()));
            }
            catch { /* a drive that cannot be read is skipped */ }
        }
        return list;
    }

    public static bool IsSystemDrive(string root) =>
        string.Equals(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)), root, StringComparison.OrdinalIgnoreCase)
        || (!OperatingSystem.IsWindows() && root == "/");

    /// <summary>The folder used on a drive: the user folder on the Windows drive, X:\VideoEditor elsewhere.</summary>
    public static string FolderOn(string driveRoot) =>
        IsSystemDrive(driveRoot) ? AppPaths.Root : Path.Combine(driveRoot, "VideoEditor");

    public static DriveChoice? MostRoom() => Drives().OrderByDescending(d => d.Free).FirstOrDefault();

    public static long FreeBytes(string folder)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace; }
        catch { return -1; }
    }

    public static long FolderBytes(string path)
    {
        if (File.Exists(path)) return new FileInfo(path).Length;
        if (!Directory.Exists(path)) return 0;
        long n = 0;
        try
        {
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                n += f.Length;
        }
        catch { }
        return n;
    }

    public static bool CanWrite(string folder, out string error)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var test = Path.Combine(folder, ".write-test-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(test, "ok");
            File.Delete(test);
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = $"Cannot write to {folder}. Pick another folder. ({ex.Message})";
            return false;
        }
    }

    public static bool Same(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The folders that move with the data folder (models/cache only when they were not set to their own folder).</summary>
    static List<(string Name, string From, string To)> Parts(string newRoot)
    {
        var s = AppSettings.Current;
        var parts = new List<(string, string, string)>
        {
            ("AI engine", AppPaths.EngineDir, Path.Combine(newRoot, "engine")),
            ("FFmpeg", AppPaths.FfmpegDir, Path.Combine(newRoot, "ffmpeg")),
        };
        if (string.IsNullOrWhiteSpace(s.ModelsFolder)) parts.Add(("AI models", AppPaths.ModelsDir, Path.Combine(newRoot, "models")));
        if (string.IsNullOrWhiteSpace(s.CacheFolder)) parts.Add(("Cache", AppPaths.CacheDir, Path.Combine(newRoot, "cache")));
        return parts;
    }

    /// <summary>Bytes that would move to a new folder.</summary>
    public static long BytesToMove() => BytesToMoveCached = Parts(AppPaths.DataRoot).Sum(p => FolderBytes(p.From));
    /// <summary>The last measured value of BytesToMove (0 until measured).</summary>
    public static long BytesToMoveCached { get; private set; }

    /// <summary>
    /// Moves the engine, FFmpeg, models and cache to another folder (any drive). Copies first and
    /// switches only when everything is copied, so a cancel or a full disk leaves the old place working.
    /// </summary>
    public static async Task MoveAsync(string newRoot, IProgress<(double, string)> p, CancellationToken ct, bool forceCopy = false)
    {
        newRoot = Path.GetFullPath(newRoot);
        var oldRoot = AppPaths.DataRoot;
        if (Same(newRoot, oldRoot)) return;
        if (!CanWrite(newRoot, out var err)) throw new InvalidOperationException(err);
        var parts = Parts(newRoot);
        foreach (var part in parts)
            if (Directory.Exists(part.To) && Directory.EnumerateFileSystemEntries(part.To).Any())
                throw new InvalidOperationException($"The folder {part.To} already has files in it. Pick an empty folder.");
        var total = Math.Max(1, parts.Sum(x => FolderBytes(x.From)));
        var free = FreeBytes(newRoot);
        var sameDrive = !forceCopy && string.Equals(Path.GetPathRoot(newRoot), Path.GetPathRoot(Path.GetFullPath(oldRoot)), StringComparison.OrdinalIgnoreCase);
        if (!sameDrive && free >= 0 && free < total + 200L * 1024 * 1024)
            throw new InvalidOperationException($"Not enough space: {Fmt.Bytes(total)} needs to move but only {Fmt.Bytes(free)} is free there.");

        long copied = 0;
        var created = new List<string>();
        try
        {
            foreach (var (name, from, to) in parts)
            {
                if (!Directory.Exists(from)) continue;
                created.Add(to);
                if (sameDrive)
                {
                    p.Report((100.0 * copied / total, $"Moving {name}"));
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    Directory.Move(from, to);
                    continue;
                }
                await Task.Run(() => CopyTree(from, to, name, ref copied, total, p, ct), ct);
            }
        }
        catch
        {
            // undo: put same-drive moves back, delete half copies
            foreach (var (_, from, to) in parts)
            {
                try
                {
                    if (sameDrive && Directory.Exists(to) && !Directory.Exists(from)) Directory.Move(to, from);
                    else if (!sameDrive && created.Contains(to) && Directory.Exists(to)) Directory.Delete(to, true);
                }
                catch { }
            }
            throw;
        }

        // the engine's Python remembers its folder: point it at the new place
        FixVenvConfig(Path.Combine(oldRoot, "engine"), Path.Combine(newRoot, "engine"));
        foreach (var venv in new[] { "venv", "venv.new" })
            try { Engine.MakeVenvRelocatable(Path.Combine(newRoot, "engine", venv), Path.Combine(newRoot, "engine")); }
            catch (Exception ex) { Log.Write("Could not fix the engine launcher after the move: " + ex.Message); }

        var s = AppSettings.Current;
        var oldFfmpegDir = AppPaths.FfmpegDir;
        s.DataFolder = Same(newRoot, AppPaths.Root) ? "" : newRoot;
        s.DataFolderChosen = true;
        if (s.FfmpegPath.StartsWith(oldFfmpegDir, StringComparison.OrdinalIgnoreCase))
            s.FfmpegPath = Path.Combine(AppPaths.FfmpegDir, Path.GetFileName(s.FfmpegPath));
        s.Save();

        if (!sameDrive)
        {
            p.Report((99, "Removing the old copy"));
            foreach (var (_, from, _) in parts)
                try { if (Directory.Exists(from)) Directory.Delete(from, true); } catch (Exception ex) { Log.Write("Could not delete old folder " + from + ": " + ex.Message); }
        }
        p.Report((100, "Moved to " + newRoot));
    }

    static void CopyTree(string from, string to, string name, ref long copied, long total, IProgress<(double, string)> p, CancellationToken ct)
    {
        var buf = new byte[1 << 20];
        var last = DateTime.MinValue;
        // links (uv makes a junction "cpython-3.11-..." to "cpython-3.11.x-...") are skipped, not copied twice
        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var dir in Directory.EnumerateDirectories(from, "*", opts))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", opts))
        {
            ct.ThrowIfCancellationRequested();
            var dest = Path.Combine(to, Path.GetRelativePath(from, file));
            using (var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var dst = new FileStream(dest, FileMode.CreateNew, FileAccess.Write))
            {
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    dst.Write(buf, 0, n);
                    copied += n;
                    if ((DateTime.Now - last).TotalMilliseconds > 250)
                    {
                        last = DateTime.Now;
                        p.Report((Math.Min(98.9, 100.0 * copied / total), $"Copying {name}: {Fmt.Bytes(copied)} of {Fmt.Bytes(total)}"));
                    }
                }
            }
            File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(file));
        }
    }

    /// <summary>pyvenv.cfg holds the full path of the engine's Python; rewrite it after a move.</summary>
    public static void FixVenvConfig(string oldEngineDir, string newEngineDir)
    {
        foreach (var venv in new[] { "venv", "venv.new" })
        {
            var cfg = Path.Combine(newEngineDir, venv, "pyvenv.cfg");
            if (!File.Exists(cfg)) continue;
            var text = File.ReadAllText(cfg);
            var fixedText = ReplaceIgnoreCase(text, oldEngineDir.TrimEnd('\\', '/'), newEngineDir.TrimEnd('\\', '/'));
            if (fixedText != text) File.WriteAllText(cfg, fixedText);
        }
    }

    public static string ReplaceIgnoreCase(string text, string find, string with)
    {
        if (find.Length == 0) return text;
        var sb = new System.Text.StringBuilder();
        int i = 0, j;
        while ((j = text.IndexOf(find, i, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            sb.Append(text, i, j - i).Append(with);
            i = j + find.Length;
        }
        return sb.Append(text, i, text.Length - i).ToString();
    }
}
