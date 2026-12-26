namespace VideoEditor;

/// <summary>Drive + folder choice for the big files, with the space needed and the space free.</summary>
public sealed class LocationPicker : FlowLayoutPanel
{
    readonly ComboBox _drives = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 520 };
    readonly TextBox _folder = new() { Width = 420 };
    readonly Label _info = new() { AutoSize = true, MaximumSize = new Size(600, 0), Margin = new Padding(3, 4, 3, 6) };
    bool _setting;

    /// <summary>Bytes that will be written to the chosen folder.</summary>
    public Func<long> NeedBytes { get; set; } = () => 0;
    public string Folder => _folder.Text.Trim();
    public bool Enough { get; private set; } = true;

    public LocationPicker(string initial)
    {
        FlowDirection = FlowDirection.TopDown;
        WrapContents = false;
        AutoSize = true;
        Margin = new Padding(0);
        var drives = DataLocation.Drives();
        var best = drives.OrderByDescending(d => d.Free).FirstOrDefault();
        foreach (var d in drives)
            _drives.Items.Add(new Choice(d.Root, d + (d == best && drives.Count > 1 ? "   ← most free space" : "")));
        _folder.Text = initial;
        SelectDriveOf(initial);
        _drives.SelectedIndexChanged += (_, _) =>
        {
            if (_setting || _drives.SelectedItem is not Choice c) return;
            _setting = true;
            _folder.Text = DataLocation.FolderOn(c.Value);
            _setting = false;
            UpdateInfo();
        };
        _folder.TextChanged += (_, _) =>
        {
            if (_setting) return;
            _setting = true;
            SelectDriveOf(_folder.Text);
            _setting = false;
            UpdateInfo();
        };
        var browse = Theme.Btn("Browse...", (_, _) =>
        {
            using var d = new FolderBrowserDialog { SelectedPath = Directory.Exists(Folder) ? Folder : "", Description = "Folder for the AI engine, models and FFmpeg", UseDescriptionForTitle = true };
            if (d.ShowDialog(FindForm()) == DialogResult.OK)
                _folder.Text = d.SelectedPath.EndsWith("VideoEditor", StringComparison.OrdinalIgnoreCase) ? d.SelectedPath : Path.Combine(d.SelectedPath, "VideoEditor");
        });
        Controls.Add(Row(Lbl("Drive", 60), _drives));
        Controls.Add(Row(Lbl("Folder", 60), _folder, browse));
        Controls.Add(_info);
        UpdateInfo();
    }

    void SelectDriveOf(string folder)
    {
        string? root = null;
        try { root = Path.GetPathRoot(Path.GetFullPath(folder)); } catch { }
        var match = _drives.Items.Cast<Choice>().FirstOrDefault(c => string.Equals(c.Value, root, StringComparison.OrdinalIgnoreCase));
        if (match != null) _drives.SelectedItem = match;
    }

    public void UpdateInfo()
    {
        long need = 0;
        try { need = NeedBytes(); } catch { }
        long free = -1;
        try { if (Folder.Length > 0) free = DataLocation.FreeBytes(Folder); } catch { }
        Enough = free < 0 || free >= need + 300L * 1048576;
        var drive = Folder.Length > 0 ? (Path.GetPathRoot(Folder) ?? "").TrimEnd('\\') : "";
        _info.Text = (need > 0 ? $"Needs about {Fmt.Bytes(need)} here. " : "") +
                     (free >= 0 ? $"{Fmt.Bytes(free)} free on {drive}." : "") +
                     (Enough ? "" : "  Not enough space: pick another drive.");
        _info.ForeColor = Enough ? Theme.Muted : Theme.Warn;
    }

    static Label Lbl(string t, int w) => new() { Text = t, AutoSize = true, MinimumSize = new Size(w, 0), Margin = new Padding(3, 7, 3, 3) };

    static FlowLayoutPanel Row(params Control[] cs)
    {
        var r = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
        r.Controls.AddRange(cs);
        return r;
    }
}

// ------------------------------------------------------------------------------------------------

/// <summary>Moves the engine, models, FFmpeg and cache to another folder or drive.</summary>
public sealed class MoveDataForm : DialogBase
{
    readonly LocationPicker _picker;
    readonly ProgressBar _bar = new() { Width = 600, Height = 8 };
    readonly Label _step = new() { AutoSize = true, Tag = "muted", MaximumSize = new Size(600, 0) };
    readonly Button _move;
    long _size = -1;
    CancellationTokenSource? _cts;

    public MoveDataForm() : base("Move engine and models", 680, 420, okCancel: false)
    {
        _picker = new LocationPicker(AppPaths.DataRoot) { NeedBytes = () => Math.Max(0, _size) };
        _move = Theme.Btn("Move here", async (_, _) => await MoveAsync(), primary: true);
        Body.Controls.Add(Note($"Now in: {AppPaths.DataRoot}"));
        Body.Controls.Add(_picker);
        Body.Controls.Add(Row(_move, Theme.Btn("Stop", (_, _) => _cts?.Cancel())));
        Body.Controls.Add(_bar);
        Body.Controls.Add(_step);
        Body.Controls.Add(Note("The files are copied first. The old place keeps working until the copy is complete, then it is removed. Settings and logs stay in your user folder (they are tiny)."));
        Load += async (_, _) =>
        {
            _step.Text = "Measuring the size...";
            _size = await Task.Run(DataLocation.BytesToMove);
            _step.Text = $"{Fmt.Bytes(_size)} to move.";
            _picker.UpdateInfo();
        };
        FormClosing += (_, e) =>
        {
            if (_cts == null) return;
            if (MessageBox.Show(this, "Stop moving? Nothing is lost: the old place stays as it was.", Text, MessageBoxButtons.YesNo) == DialogResult.Yes) _cts.Cancel();
            e.Cancel = true;
        };
    }

    async Task MoveAsync()
    {
        var target = _picker.Folder;
        if (target.Length == 0) return;
        if (DataLocation.Same(target, AppPaths.DataRoot)) { _step.Text = "That is where the files already are."; return; }
        if (JobQueue.Main?.AnyActive == true) { MessageBox.Show(this, "Wait until the running jobs finish (or cancel them), then move.", Text); return; }
        if (!_picker.Enough) { MessageBox.Show(this, "There is not enough free space on that drive.", Text); return; }
        _cts = new CancellationTokenSource();
        _move.Enabled = false;
        var prog = new Progress<(double, string)>(x => { _bar.Value = (int)Math.Clamp(x.Item1, 0, 100); _step.Text = x.Item2; });
        try
        {
            await DataLocation.MoveAsync(target, prog, _cts.Token);
            if (Engine.Installed)
            {
                _step.Text = "Checking the AI engine in its new place...";
                try { await Engine.RunAsync(new[] { "detect" }, null, CancellationToken.None); _step.Text = "Done. Everything now lives in " + AppPaths.DataRoot; }
                catch (Exception ex)
                {
                    Log.Write("Engine check after move failed: " + ex);
                    _step.Text = "Moved, but the AI engine does not start from the new place. Open AI engine setup and click 'Reinstall AI engine' (models are kept).";
                }
            }
            else _step.Text = "Done. Everything now lives in " + AppPaths.DataRoot;
        }
        catch (OperationCanceledException) { _step.Text = "Stopped. Nothing was moved."; _bar.Value = 0; }
        catch (Exception ex) { _step.Text = "Not moved."; ErrorDialog.Show(this, "Move failed", ex.Message + "\n\n" + ex); }
        finally { _cts = null; _move.Enabled = true; }
    }
}

// ------------------------------------------------------------------------------------------------

/// <summary>Every AI model with its size and status: download (one, selected, all) or delete.</summary>
public sealed class ModelsForm : DialogBase
{
    readonly ListView _list = new() { View = View.Details, FullRowSelect = true, CheckBoxes = true, Width = 700, Height = 330, HideSelection = false };
    readonly Label _where = new() { AutoSize = true, MaximumSize = new Size(700, 0), Tag = "muted" };
    readonly ProgressBar _bar = new() { Width = 700, Height = 8 };
    readonly Label _step = new() { AutoSize = true, MaximumSize = new Size(700, 0) };
    readonly CheckBox _allow = new() { Text = "Allow downloading models from the internet when one is missing", AutoSize = true };
    readonly Button _dlSel, _dlAll, _del;
    List<ModelEntry> _models = new();
    CancellationTokenSource? _cts;

    public ModelsForm() : base("AI models", 780, 680, okCancel: false)
    {
        _list.Columns.Add("Model", 200);
        _list.Columns.Add("Used for", 280);
        _list.Columns.Add("Size", 80);
        _list.Columns.Add("Status", 130);
        _dlSel = Theme.Btn("Download ticked", async (_, _) => await DownloadAsync(Ticked().Where(m => !m.Installed).ToList()), primary: true);
        _dlAll = Theme.Btn("Download all", async (_, _) => await DownloadAsync(_models.Where(m => !m.Installed).ToList()));
        _del = Theme.Btn("Delete ticked", (_, _) => DeleteTicked());
        _allow.Checked = AppSettings.Current.AllowModelDownloads;
        _allow.CheckedChanged += (_, _) => { AppSettings.Current.AllowModelDownloads = _allow.Checked; AppSettings.Current.Save(); };

        Body.Controls.Add(Note("Download the models once and the app works with no internet at all. Models you never use can be deleted to free space."));
        Body.Controls.Add(_where);
        Body.Controls.Add(Row(Theme.Btn("Tick the ones in use", (_, _) => Tick(m => ModelStore.InUse().Contains(m.Name))),
            Theme.Btn("Tick missing", (_, _) => Tick(m => !m.Installed)), Theme.Btn("Untick all", (_, _) => Tick(_ => false))));
        Body.Controls.Add(_list);
        Body.Controls.Add(Row(_dlSel, _dlAll, _del, Theme.Btn("Stop", (_, _) => _cts?.Cancel())));
        Body.Controls.Add(_bar);
        Body.Controls.Add(_step);
        Body.Controls.Add(_allow);
        Load += async (_, _) => await RefreshAsync();
        FormClosing += (_, e) =>
        {
            if (_cts == null) return;
            if (MessageBox.Show(this, "Stop the download? What is already downloaded is kept and continues next time.", Text, MessageBoxButtons.YesNo) == DialogResult.Yes) _cts.Cancel();
            else e.Cancel = true;
        };
    }

    IEnumerable<ModelEntry> Ticked() => _list.CheckedItems.Cast<ListViewItem>().Select(i => (ModelEntry)i.Tag!);

    void Tick(Func<ModelEntry, bool> pick)
    {
        foreach (ListViewItem i in _list.Items) i.Checked = pick((ModelEntry)i.Tag!);
    }

    void SetBusy(bool busy)
    {
        _dlSel.Enabled = _dlAll.Enabled = _del.Enabled = !busy && Engine.Installed;
    }

    async Task RefreshAsync()
    {
        var free = DataLocation.FreeBytes(AppPaths.ModelsDir.Length > 0 ? AppPaths.ModelsDir : AppPaths.DataRoot);
        _where.Text = $"Kept in {AppPaths.ModelsDir}  ({(free >= 0 ? Fmt.Bytes(free) : "?")} free). Change the place in Settings > Storage.";
        if (!Engine.Installed)
        {
            _step.Text = "Install the AI engine first (Tools > AI engine and FFmpeg setup).";
            _step.ForeColor = Theme.Warn;
            SetBusy(true);
            return;
        }
        try
        {
            _step.Text = "Checking which models are downloaded...";
            var ticked = Ticked().Select(m => m.Name).ToHashSet();
            _models = await ModelStore.ListAsync(CancellationToken.None);
            var inUse = ModelStore.InUse();
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var m in _models)
            {
                var status = m.Installed ? "Downloaded" : m.Partial ? "Half downloaded" : "Not downloaded";
                if (inUse.Contains(m.Name)) status = "In use, " + status.ToLowerInvariant();
                var it = new ListViewItem(new[] { m.Title, m.Use, Fmt.Mb(m.SizeMb), status })
                {
                    Tag = m, Checked = ticked.Contains(m.Name), ToolTipText = m.Name,
                    ForeColor = m.Installed ? Theme.Good : m.Partial ? Theme.Warn : Theme.Text,
                };
                _list.Items.Add(it);
            }
            _list.EndUpdate();
            var missing = _models.Where(m => !m.Installed).ToList();
            var missingMb = missing.Sum(m => Math.Max(0, m.SizeMb - m.OnDiskMb));
            _dlAll.Text = missing.Count == 0 ? "All downloaded" : $"Download all ({Fmt.Mb(missingMb)})";
            var have = _models.Where(m => m.Installed).Sum(m => m.OnDiskMb);
            _step.ForeColor = Theme.Text;
            _step.Text = $"{_models.Count(m => m.Installed)} of {_models.Count} downloaded ({Fmt.Mb(have)} on disk).";
            SetBusy(false);
            _dlAll.Enabled = missing.Count > 0;
        }
        catch (Exception ex)
        {
            _step.Text = "Could not read the models list.";
            ErrorDialog.Show(this, "AI models", ex.Message);
        }
    }

    async Task DownloadAsync(List<ModelEntry> list)
    {
        if (list.Count == 0) { _step.Text = "Nothing to download: tick models that are not downloaded yet."; return; }
        var needMb = list.Sum(m => Math.Max(0, m.SizeMb - m.OnDiskMb));
        var free = DataLocation.FreeBytes(AppPaths.ModelsDir);
        if (free >= 0 && free < (needMb + 500L) * 1048576)
        {
            MessageBox.Show(this, $"Not enough space: these models need {Fmt.Mb(needMb)} but {Fmt.Bytes(free)} is free.\n\nFree some space, download fewer models, or move the storage to another drive in Settings.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _cts = new CancellationTokenSource();
        SetBusy(true);
        var started = DateTime.Now;
        var prog = new Progress<(double, string)>(x =>
        {
            _bar.Value = (int)Math.Clamp(x.Item1, 0, 100);
            var secs = (DateTime.Now - started).TotalSeconds;
            var left = x.Item1 > 2 && secs > 5 ? $", about {Fmt.Time(secs * (100 - x.Item1) / x.Item1)} left" : "";
            _step.Text = $"{x.Item1:0}%  {x.Item2}{left}";
        });
        try
        {
            await ModelStore.DownloadAsync(list, prog, _cts.Token);
            _bar.Value = 100;
        }
        catch (OperationCanceledException) { _step.Text = "Stopped. What was downloaded is kept and continues next time."; }
        catch (Exception ex) { ErrorDialog.Show(this, "Download failed", ex.Message); }
        finally
        {
            _cts = null;
            await RefreshAsync();
        }
    }

    void DeleteTicked()
    {
        var list = Ticked().Where(m => m.Installed || m.Partial).ToList();
        if (list.Count == 0) { _step.Text = "Tick downloaded models to delete them."; return; }
        var mb = list.Sum(m => m.OnDiskMb);
        var used = list.Where(m => ModelStore.InUse().Contains(m.Name)).Select(m => m.Title).ToList();
        var msg = $"Delete {list.Count} model(s) and free {Fmt.Mb(mb)}?" +
                  (used.Count > 0 ? $"\n\nIn use by your settings: {string.Join(", ", used)}. They will download again when needed (if downloads are allowed)." : "");
        if (MessageBox.Show(this, msg, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        try { foreach (var m in list) ModelStore.Delete(m); }
        catch (Exception ex) { ErrorDialog.Show(this, "Delete failed", ex.Message); }
        _ = RefreshAsync();
    }
}

// ------------------------------------------------------------------------------------------------

/// <summary>The version history (CHANGELOG.md inside the app).</summary>
public sealed class WhatsNewForm : DialogBase
{
    public static string Changelog()
    {
        using var s = typeof(WhatsNewForm).Assembly.GetManifestResourceStream("CHANGELOG.md");
        if (s == null) return "";
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    public WhatsNewForm(bool afterUpdate) : base("What's new", 640, 560, okCancel: false)
    {
        Body.Controls.Add(Head(afterUpdate ? $"Updated to version {AboutForm.Version}" : $"Video Editor {AboutForm.Version}"));
        var text = Changelog().Replace("\r\n", "\n");
        var lines = text.Split('\n').Where(l => !l.StartsWith("# ")).Select(l =>
            l.StartsWith("## ") ? Environment.NewLine + "Version " + l[3..] : l.StartsWith("- ") ? "  • " + l[2..] : l);
        var box = new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, WordWrap = true,
            Text = string.Join(Environment.NewLine, lines).Trim(), Width = LogicalToDeviceUnits(590), Height = LogicalToDeviceUnits(400),
            BackColor = Theme.Panel, ForeColor = Theme.Text, BorderStyle = BorderStyle.None, Font = new Font("Segoe UI", 10f),
        };
        box.SelectionStart = 0;
        Body.Controls.Add(box);
    }

    /// <summary>Shows the window once after the app was updated (not on the very first start).</summary>
    public static void ShowIfUpdated(IWin32Window owner)
    {
        var s = AppSettings.Current;
        var now = AboutForm.Version;
        if (s.LastSeenVersion == now) return;
        var first = s.LastSeenVersion.Length == 0 && !s.DataFolderChosen;
        s.LastSeenVersion = now;
        s.Save();
        if (first) return;
        using var f = new WhatsNewForm(true);
        f.ShowDialog(owner);
    }
}

// ------------------------------------------------------------------------------------------------

public sealed class AboutForm : DialogBase
{
    public static string Version => Application.ProductVersion.Split('+')[0];

    public AboutForm() : base("About Video Editor", 600, 560, okCancel: false)
    {
        Body.Controls.Add(Head("Video Editor"));
        Body.Controls.Add(Note($"Version {Version}"));
        Body.Controls.Add(Note("Offline subtitles in many languages, audio extraction and background music reduction. Everything runs on this PC; nothing is uploaded."));
        Body.Controls.Add(Head("Made with"));
        Body.Controls.Add(Note(
            "Whisper speech models by OpenAI, run with faster-whisper (MIT)\n" +
            "Demucs voice / music separation by Meta (MIT)\n" +
            "M2M100 offline translator by Meta (MIT), run with Hugging Face Transformers (Apache 2.0)\n" +
            "OpenVoice V2 voice changer by MyShell and MIT (MIT); built-in voice samples made with Kokoro TTS (Apache 2.0)\n" +
            "PyTorch (BSD) and torch-directml (MIT)\n" +
            "Microsoft Edge WebView2 for the video player\n" +
            "FFmpeg, downloaded separately by the setup (this build is GPL)"));
        Body.Controls.Add(Note("FFmpeg is a separate program that the app runs; it is not built into this app. Its license (GPL) is in the FFmpeg folder."));
        Body.Controls.Add(Head("Storage"));
        Body.Controls.Add(Note($"Engine, models and FFmpeg: {AppPaths.DataRoot}\nSettings and logs: {AppPaths.Root}"));
        Body.Controls.Add(Row(Theme.Btn("Open storage folder", (_, _) => MainForm.OpenFolder(AppPaths.DataRoot)),
            Theme.Btn("Open logs folder", (_, _) => MainForm.OpenFolder(AppPaths.LogDir))));
    }
}

// ------------------------------------------------------------------------------------------------

/// <summary>First-time setup: where to keep the big files, FFmpeg, the AI engine and the models.</summary>
public sealed class SetupForm : DialogBase
{
    readonly LocationPicker _picker;
    readonly Label _ffStatus = new() { AutoSize = true };
    readonly Label _engStatus = new() { AutoSize = true };
    readonly Label _gpus = new() { AutoSize = true, MaximumSize = new Size(600, 0), Text = "Looking for GPUs..." };
    readonly RadioButton[] _flavors;
    readonly RadioButton _mUsed = new() { AutoSize = true, Checked = true };
    readonly RadioButton _mAll = new() { AutoSize = true };
    readonly RadioButton _mLater = new() { AutoSize = true, Text = "Download each model the first time it is needed (needs internet then)" };
    readonly ProgressBar _bar = new() { Width = 600, Height = 8 };
    readonly Label _step = new() { AutoSize = true, MaximumSize = new Size(600, 0) };
    readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = 600, Height = 110, Font = new Font("Consolas", 8.5f) };
    readonly Button _goBtn, _ffBtn, _engBtn;
    CancellationTokenSource? _cts;

    public SetupForm() : base("Setup: AI engine, models and FFmpeg", 700, 820, okCancel: false)
    {
        var s = AppSettings.Current;
        var anythingHere = Engine.Installed || Directory.Exists(AppPaths.FfmpegDir) || Directory.Exists(AppPaths.ModelsDir);
        var initial = s.DataFolderChosen || anythingHere ? AppPaths.DataRoot
            : DataLocation.MostRoom() is { } best ? DataLocation.FolderOn(best.Root) : AppPaths.Root;
        _picker = new LocationPicker(initial) { NeedBytes = NeedBytes };
        _flavors = EngineInstaller.Flavors.Select(f => new RadioButton { Text = $"{f.Label}  ({f.Size})", AutoSize = true, Tag = f.Key }).ToArray();
        _goBtn = Theme.Btn("Install everything", async (_, _) => await RunAsync(ffmpeg: true, engine: true, models: true, force: false), primary: true);
        _ffBtn = Theme.Btn("Download FFmpeg", async (_, _) => await RunAsync(ffmpeg: true, engine: false, models: false, force: true));
        _engBtn = Theme.Btn("Install AI engine", async (_, _) => await RunAsync(ffmpeg: false, engine: true, models: false, force: true));
        _mUsed.Text = $"Download the models my settings use now ({Fmt.Mb(ModelCatalog.InUseMb)}), so it works offline";
        _mAll.Text = $"Download all models now ({Fmt.Mb(ModelCatalog.TotalMb)})";
        foreach (var r in _flavors.Concat(new[] { _mUsed, _mAll, _mLater })) r.CheckedChanged += (_, _) => _picker.UpdateInfo();

        Body.Controls.Add(Head("1. Where to keep the big files"));
        Body.Controls.Add(Note("The AI engine, the models and FFmpeg take several GB. Pick any drive with enough free space; it does not have to be C:. You can move them later in Settings."));
        Body.Controls.Add(_picker);
        Body.Controls.Add(Head("2. FFmpeg (video tool)"));
        Body.Controls.Add(_ffStatus);
        Body.Controls.Add(Row(_ffBtn, Theme.Btn("Use my own ffmpeg.exe...", (_, _) => PickFfmpeg())));
        Body.Controls.Add(Head("3. AI engine (Whisper, Demucs, translator)"));
        Body.Controls.Add(_engStatus);
        Body.Controls.Add(_gpus);
        foreach (var r in _flavors) Body.Controls.Add(r);
        Body.Controls.Add(Row(_engBtn));
        Body.Controls.Add(Head("4. AI models"));
        var models = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0) };
        models.Controls.AddRange(new Control[] { _mUsed, _mAll, _mLater });
        Body.Controls.Add(models);
        Body.Controls.Add(Row(Theme.Btn("Choose models one by one...", (_, _) => { using var f = new ModelsForm(); f.ShowDialog(this); })));
        Body.Controls.Add(Head(""));
        Body.Controls.Add(Row(_goBtn, Theme.Btn("Stop", (_, _) => _cts?.Cancel()), Theme.Btn("Open folder", (_, _) => MainForm.OpenFolder(AppPaths.DataRoot))));
        Body.Controls.Add(_bar);
        Body.Controls.Add(_step);
        Body.Controls.Add(_log);
        Load += async (_, _) =>
        {
            Refresh2();
            _ = Task.Run(DataLocation.BytesToMove).ContinueWith(_ => { if (!IsDisposed) BeginInvoke(() => _picker.UpdateInfo()); });
            await DetectAsync();
        };
        FormClosing += (_, e) =>
        {
            if (_cts == null) return;
            if (MessageBox.Show(this, "Stop the installation? What is already done is kept.", Text, MessageBoxButtons.YesNo) == DialogResult.Yes) _cts.Cancel();
            e.Cancel = true;
        };
    }

    string Flavor => _flavors.FirstOrDefault(r => r.Checked)?.Tag as string ?? "cpu";

    long NeedBytes()
    {
        long mb = 0;
        var here = _picker == null || DataLocation.Same(_picker.Folder.Length > 0 ? _picker.Folder : AppPaths.DataRoot, AppPaths.DataRoot);
        if (!here) mb += DataLocation.BytesToMoveCached / 1048576;
        if (FFmpeg.FindFfmpeg() == null) mb += DataLocation.FfmpegMb;
        if (!Engine.Installed) mb += DataLocation.EngineMb(Flavor) + DataLocation.EngineInstallExtraMb(Flavor);
        if (_mUsed.Checked) mb += ModelCatalog.InUseMb;
        else if (_mAll.Checked) mb += ModelCatalog.TotalMb;
        return mb * 1048576;
    }

    void Refresh2()
    {
        var ff = FFmpeg.FindFfmpeg();
        _ffStatus.Text = ff != null ? "Installed: " + ff : "Not installed yet.";
        _ffStatus.ForeColor = ff != null ? Theme.Good : Theme.Warn;
        _ffBtn.Text = ff != null ? "Download FFmpeg again" : "Download FFmpeg only";
        var s = AppSettings.Current;
        _engStatus.Text = Engine.Installed ? $"Installed ({(s.EngineFlavor.Length > 0 ? s.EngineFlavor.ToUpperInvariant() : "unknown")} version) in {AppPaths.EngineDir}" : "Not installed yet.";
        _engStatus.ForeColor = Engine.Installed ? Theme.Good : Theme.Warn;
        _engBtn.Text = Engine.Installed ? "Reinstall AI engine" : "Install AI engine only";
        _goBtn.Text = Engine.Installed && ff != null ? "Apply (download the models)" : "Install everything";
        _picker.UpdateInfo();
    }

    async Task DetectAsync()
    {
        try
        {
            var gpus = await GpuDetect.DetectAsync(CancellationToken.None);
            var (flavor, why) = GpuDetect.Recommend(gpus);
            _gpus.Text = (gpus.Count == 0 ? "No GPU found." : "Your GPU: " + string.Join("; ", gpus)) + "\n" + why;
            var pick = AppSettings.Current.EngineFlavor.Length > 0 && Engine.Installed ? AppSettings.Current.EngineFlavor : flavor;
            foreach (var r in _flavors) r.Checked = (string)r.Tag! == pick;
            foreach (var r in _flavors) if ((string)r.Tag! == flavor) r.Text += "   ← recommended";
        }
        catch (Exception ex) { _gpus.Text = "Could not look for GPUs: " + ex.Message; if (!_flavors.Any(r => r.Checked)) _flavors[^1].Checked = true; }
        _picker.UpdateInfo();
    }

    void PickFfmpeg()
    {
        using var d = new OpenFileDialog { Filter = "ffmpeg.exe|ffmpeg.exe" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        if (!File.Exists(Path.Combine(Path.GetDirectoryName(d.FileName)!, "ffprobe.exe")))
        { MessageBox.Show(this, "ffprobe.exe must be in the same folder.", Text); return; }
        AppSettings.Current.FfmpegPath = d.FileName;
        AppSettings.Current.Save();
        Refresh2();
    }

    /// <summary>Uses the folder from step 1: moves what is already installed there, or just remembers it.</summary>
    async Task<bool> ApplyLocationAsync(IProgress<(double, string)> prog, CancellationToken ct)
    {
        var s = AppSettings.Current;
        var target = _picker.Folder;
        if (target.Length == 0) { MessageBox.Show(this, "Pick a folder in step 1.", Text); return false; }
        try { target = Path.GetFullPath(target); }
        catch { MessageBox.Show(this, "The folder in step 1 is not a valid path.", Text); return false; }
        if (DataLocation.Same(target, AppPaths.DataRoot))
        {
            if (!DataLocation.CanWrite(target, out var e1)) { MessageBox.Show(this, e1, Text); return false; }
            if (!s.DataFolderChosen) { s.DataFolderChosen = true; s.Save(); }
            return true;
        }
        if (!DataLocation.CanWrite(target, out var err)) { MessageBox.Show(this, err, Text); return false; }
        var existing = await Task.Run(DataLocation.BytesToMove, ct);
        if (existing > 1048576)
        {
            if (MessageBox.Show(this, $"{Fmt.Bytes(existing)} is already installed in {AppPaths.DataRoot}.\n\nMove it to {target}?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return false;
            if (JobQueue.Main?.AnyActive == true) { MessageBox.Show(this, "Wait until the running jobs finish, then try again.", Text); return false; }
            await DataLocation.MoveAsync(target, prog, ct);
        }
        else
        {
            s.DataFolder = DataLocation.Same(target, AppPaths.Root) ? "" : target;
            s.DataFolderChosen = true;
            s.Save();
        }
        Log.Write("Storage folder: " + AppPaths.DataRoot);
        return true;
    }

    async Task RunAsync(bool ffmpeg, bool engine, bool models, bool force)
    {
        if (!_picker.Enough && MessageBox.Show(this, "The chosen drive may not have enough free space. Continue anyway?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _goBtn.Enabled = _ffBtn.Enabled = _engBtn.Enabled = false;
        string stepName = "";
        var started = DateTime.Now;
        var prog = new Progress<(double, string)>(x =>
        {
            _bar.Value = (int)Math.Clamp(x.Item1, 0, 100);
            _step.Text = $"{stepName}{x.Item1:0}%  {x.Item2}";
        });
        void LogLine(string l) => BeginInvoke(() => { if (_log.TextLength > 100_000) _log.Clear(); _log.AppendText(l + Environment.NewLine); });
        _step.ForeColor = Theme.Text;
        try
        {
            stepName = "Storage: ";
            if (!await ApplyLocationAsync(prog, ct)) return;
            Refresh2();

            if (ffmpeg && (force || FFmpeg.FindFfmpeg() == null))
            {
                stepName = "FFmpeg: ";
                await Task.Run(() => EngineInstaller.InstallFfmpegAsync(prog, ct));
                Refresh2();
            }
            if (engine && (force || !Engine.Installed))
            {
                stepName = "AI engine: ";
                var flavor = Flavor;
                await Task.Run(() => EngineInstaller.InstallEngineAsync(flavor, prog, LogLine, ct));
                _step.Text = "Checking which devices the engine can use...";
                var info = await Engine.RunAsync(new[] { "detect" }, null, ct);
                var cuda = info.GetProperty("cuda").GetProperty("available").GetBoolean();
                var dml = info.GetProperty("directml").GetProperty("available").GetBoolean();
                LogLine($"Engine ready. CUDA: {(cuda ? "yes" : "no")}, DirectML: {(dml ? "yes" : "no")}, CPU: yes.");
                if (flavor == "cuda" && !cuda)
                    MessageBox.Show(this, "The CUDA engine is installed but it cannot see an NVIDIA GPU. Update the NVIDIA driver, or reinstall as DirectML. The CPU works meanwhile.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                if (flavor == "directml" && !dml)
                    MessageBox.Show(this, "DirectML could not find a GPU. The CPU will be used.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Refresh2();
            }
            if (models && !_mLater.Checked && Engine.Installed)
            {
                stepName = "Models: ";
                _step.Text = "Checking which models are downloaded...";
                var list = await ModelStore.ListAsync(ct);
                var inUse = ModelStore.InUse();
                var todo = list.Where(m => !m.Installed && (_mAll.Checked || inUse.Contains(m.Name))).ToList();
                if (todo.Count > 0)
                {
                    var needMb = todo.Sum(m => Math.Max(0, m.SizeMb - m.OnDiskMb));
                    var free = DataLocation.FreeBytes(AppPaths.ModelsDir);
                    if (free >= 0 && free < (needMb + 500L) * 1048576)
                        throw new InvalidOperationException($"Not enough free space for the models: {Fmt.Mb(needMb)} needed, {Fmt.Bytes(free)} free. Pick fewer models or another drive.");
                    await ModelStore.DownloadAsync(todo, prog, ct);
                }
            }
            stepName = "";
            _bar.Value = 100;
            _step.Text = "All set. " + (FFmpeg.FindFfmpeg() != null && Engine.Installed ? "You can close this window and start working." : "");
            _step.ForeColor = Theme.Good;
        }
        catch (OperationCanceledException) { _step.Text = "Stopped. What was finished is kept."; }
        catch (Exception ex)
        {
            _step.Text = "Did not finish: " + ErrorDialog.Friendly(ex.Message);
            _step.ForeColor = Theme.Warn;
            LogLine(ex.ToString());
            ErrorDialog.Show(this, "Setup did not finish", ex.Message);
        }
        finally
        {
            _cts = null;
            _goBtn.Enabled = _ffBtn.Enabled = _engBtn.Enabled = true;
            Refresh2();
        }
    }
}
