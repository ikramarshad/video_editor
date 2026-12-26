using System.Text.Json;

namespace VideoEditor;

static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        AppSettings.Load();
        Application.ThreadException += (_, e) =>
        {
            Log.Write("UI error: " + e.Exception);
            try { ErrorDialog.Show(Form.ActiveForm!, "Video Editor", e.Exception.Message + "\n\n" + e.Exception); }
            catch { MessageBox.Show("Something went wrong. Details are in the log (Tools > Open logs folder).", "Video Editor"); }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("Fatal: " + e.ExceptionObject);
        Log.Write($"Video Editor {Application.ProductVersion} starting");
        Application.Run(new MainForm());
    }
}

/// <summary>Base for small dark dialogs with OK / Cancel.</summary>
public abstract class DialogBase : Form
{
    protected readonly FlowLayoutPanel Body = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(14) };
    protected readonly FlowLayoutPanel Buttons = new() { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 48, Padding = new Padding(8) };

    protected DialogBase(string title, int w, int h, bool okCancel = true)
    {
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = title;
        Size = new Size(w, h);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ShowInTaskbar = false;
        Controls.Add(Body);
        Controls.Add(Buttons);
        if (okCancel)
        {
            var ok = Theme.Btn("OK", (_, _) => { if (OnOk()) { DialogResult = DialogResult.OK; Close(); } }, primary: true, width: 90);
            var cancel = Theme.Btn("Cancel", (_, _) => { DialogResult = DialogResult.Cancel; Close(); }, width: 90);
            Buttons.Controls.Add(cancel);
            Buttons.Controls.Add(ok);
            CancelButton = cancel;
        }
        else
        {
            var close = Theme.Btn("Close", (_, _) => Close(), width: 90);
            Buttons.Controls.Add(close);
            CancelButton = close;
        }
    }

    protected virtual bool OnOk() => true;

    protected override void OnLoad(EventArgs e)
    {
        Theme.Apply(this);
        base.OnLoad(e);
        // grow to fit the widest row instead of showing a sideways scrollbar (large fonts, 150% scaling)
        Body.PerformLayout();
        var need = Body.Controls.Cast<Control>().Where(c => c.Visible).Select(c => c.Right + c.Margin.Right - Body.AutoScrollPosition.X)
            .DefaultIfEmpty(0).Max() + Body.Padding.Right + SystemInformation.VerticalScrollBarWidth + 4;
        if (need > Body.ClientSize.Width) Width += need - Body.ClientSize.Width;
        // never taller or wider than the screen (the body scrolls instead)
        var wa = Screen.FromControl(Owner ?? this).WorkingArea;
        if (Height > wa.Height * 0.92) Height = (int)(wa.Height * 0.92);
        if (Width > wa.Width * 0.95) Width = (int)(wa.Width * 0.95);
        Location = new Point(Math.Max(wa.Left, Math.Min(Left, wa.Right - Width)), Math.Max(wa.Top, Math.Min(Top, wa.Bottom - Height)));
    }

    protected static FlowLayoutPanel Row(params Control[] cs)
    {
        var r = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
        r.Controls.AddRange(cs);
        return r;
    }

    protected static Label L(string t, int w = 0) => w > 0
        ? new Label { Text = t, AutoSize = true, MinimumSize = new Size(w, 0), Margin = new Padding(3, 7, 3, 3) }
        : new Label { Text = t, AutoSize = true, Margin = new Padding(3, 7, 3, 3) };

    protected static Label Note(string t, int width = 520) =>
        new() { Text = t, AutoSize = true, MaximumSize = new Size(width, 0), Tag = "muted", Margin = new Padding(3, 2, 3, 8) };

    protected static Label Head(string t) => new() { Text = t, AutoSize = true, Tag = "title", Margin = new Padding(3, 12, 3, 4) };

    protected static NumericUpDown Num(decimal min, decimal max, decimal val, int decimals = 0, decimal inc = 1) =>
        new() { Minimum = min, Maximum = max, DecimalPlaces = decimals, Increment = inc, Value = Math.Clamp(val, min, max), Width = 80 };
}

// ------------------------------------------------------------------------------------------------

public sealed class StyleForm : DialogBase
{
    public SubtitleStyle Result { get; private set; }
    public event Action<SubtitleStyle>? StyleEdited;

    public StyleForm(SubtitleStyle s) : base("Subtitle style", 520, 640)
    {
        Result = s;
        var font = new ComboBox { Width = 200, DropDownStyle = ComboBoxStyle.DropDown };
        foreach (var f in FontFamily.Families) font.Items.Add(f.Name);
        font.Text = s.Font;
        var size = Num(1, 20, (decimal)s.SizePercent, 1, 0.2m);
        var bold = new CheckBox { Text = "Bold", Checked = s.Bold, AutoSize = true };
        var upper = new CheckBox { Text = "UPPERCASE", Checked = s.Uppercase, AutoSize = true };
        var outline = Num(0, 3, (decimal)s.OutlinePercent, 2, 0.05m);
        var shadow = Num(0, 3, (decimal)s.ShadowPercent, 2, 0.05m);
        var box = new CheckBox { Text = "Background box", Checked = s.Box, AutoSize = true };
        var boxOpacity = Num(0, 100, s.BoxOpacity);
        var pos = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
        pos.Items.AddRange(new object[] { new Choice("bottom", "Bottom"), new Choice("middle", "Middle"), new Choice("top", "Top") });
        pos.SelectedItem = pos.Items.Cast<Choice>().FirstOrDefault(c => c.Value == s.Position) ?? pos.Items[0];
        var margin = Num(0, 45, (decimal)s.MarginPercent, 1, 0.5m);
        var karaoke = new CheckBox { Text = "Highlight each word while it is spoken", Checked = s.WordHighlight, AutoSize = true };
        var reel = new CheckBox { Text = "Reel captions (a few words at a time)", Checked = s.ReelMode, AutoSize = true };

        Button ColorBtn(string hex, Action<string> set)
        {
            var b = new Button { Width = 70, Height = 26, FlatStyle = FlatStyle.Flat, BackColor = ColorTranslator.FromHtml(hex), Tag = "color" };
            b.Click += (_, _) =>
            {
                using var d = new ColorDialog { Color = b.BackColor, FullOpen = true };
                if (d.ShowDialog(this) != DialogResult.OK) return;
                b.BackColor = d.Color;
                set($"#{d.Color.R:X2}{d.Color.G:X2}{d.Color.B:X2}");
                Changed();
            };
            return b;
        }

        void Changed()
        {
            s.Font = font.Text; s.SizePercent = (double)size.Value; s.Bold = bold.Checked; s.Uppercase = upper.Checked;
            s.OutlinePercent = (double)outline.Value; s.ShadowPercent = (double)shadow.Value; s.Box = box.Checked;
            s.BoxOpacity = (int)boxOpacity.Value; s.Position = (pos.SelectedItem as Choice)?.Value ?? "bottom"; s.MarginPercent = (double)margin.Value;
            s.WordHighlight = karaoke.Checked; s.ReelMode = reel.Checked;
            Result = s;
            StyleEdited?.Invoke(s);
        }

        Body.Controls.Add(Note("Changes show live in the player. Sizes are in percent of the video height, so they look the same on 9:16 reels and 16:9 videos."));
        Body.Controls.Add(Row(L("Font", 110), font));
        Body.Controls.Add(Row(L("Size %", 110), size, bold, upper));
        Body.Controls.Add(Row(L("Text colour", 110), ColorBtn(s.TextColor, c => s.TextColor = c), L("Highlight"), ColorBtn(s.HighlightColor, c => s.HighlightColor = c)));
        Body.Controls.Add(Row(L("Outline", 110), ColorBtn(s.OutlineColor, c => s.OutlineColor = c), L("width %"), outline));
        Body.Controls.Add(Row(L("Shadow %", 110), shadow));
        Body.Controls.Add(Row(L("Box", 110), box, ColorBtn(s.BoxColor, c => s.BoxColor = c), L("opacity %"), boxOpacity));
        Body.Controls.Add(Row(L("Position", 110), pos, L("margin %"), margin));
        Body.Controls.Add(karaoke);
        Body.Controls.Add(reel);
        foreach (var c in new Control[] { font, size, outline, shadow, boxOpacity, margin, pos })
        {
            c.TextChanged += (_, _) => Changed();
            if (c is NumericUpDown n) n.ValueChanged += (_, _) => Changed();
            if (c is ComboBox cb) cb.SelectedIndexChanged += (_, _) => Changed();
        }
        foreach (var c in new[] { bold, upper, box, karaoke, reel }) c.CheckedChanged += (_, _) => Changed();
    }

    protected override void OnLoad(EventArgs e)
    {
        var colors = new List<(Button, Color)>();
        void Collect(Control c) { foreach (Control x in c.Controls) { if (x is Button b && b.Tag as string == "color") colors.Add((b, b.BackColor)); Collect(x); } }
        Collect(this);
        base.OnLoad(e);
        foreach (var (b, c) in colors) b.BackColor = c; // theme must not paint over the colour swatches
    }
}

// ------------------------------------------------------------------------------------------------

public sealed class ExportForm : DialogBase
{
    readonly CheckBox _burn = new() { Text = "Burn subtitles into the picture (always visible, for reels)", AutoSize = true };
    readonly CheckBox _soft = new() { Text = "Add subtitles as a track (viewer can turn them on/off)", AutoSize = true };
    readonly CheckBox _music = new() { Text = "Use the new voice/music levels", AutoSize = true };
    readonly CheckBox _fx = new() { AutoSize = true };
    public bool Burn => _burn.Checked;
    public bool UseVoiceFx => _fx.Checked && _fx.Visible;
    public bool SoftSubs => _soft.Checked;
    public bool ChangeMusic => _music.Checked;

    public ExportForm(bool hasSubs, bool hasStems, bool burn, bool music, string? voiceFx = null) : base("Export video", 520, 360)
    {
        _fx.Text = "Use the voice effect: " + (voiceFx ?? "");
        _fx.Checked = voiceFx != null;
        _fx.Visible = voiceFx != null;
        _burn.Enabled = _soft.Enabled = hasSubs;
        _burn.Checked = hasSubs && burn;
        _music.Checked = music;
        Body.Controls.Add(Head("What should the new video have?"));
        Body.Controls.Add(_burn);
        Body.Controls.Add(_soft);
        Body.Controls.Add(_music);
        if (voiceFx != null) Body.Controls.Add(_fx);
        Body.Controls.Add(Note(hasStems ? "Voice and music are already separated for this video."
            : "If you tick the music option, the voice and music are separated first (takes a while, once per video)."));
        Body.Controls.Add(Note("The video is saved next to the original (or in the output folder from Settings) as MP4."));
    }

    protected override bool OnOk()
    {
        if (Burn || SoftSubs || ChangeMusic || UseVoiceFx) return true;
        MessageBox.Show(this, "Tick at least one option.", Text);
        return false;
    }
}

// ------------------------------------------------------------------------------------------------

public sealed class SettingsForm : DialogBase
{
    readonly ComboBox _device = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330 };
    readonly NumericUpDown _threads;
    readonly ComboBox _whisper = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    readonly ComboBox _compute = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    readonly NumericUpDown _beam;
    readonly ComboBox _speech = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    readonly ComboBox _target = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    readonly ComboBox _otherModel = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    readonly ComboBox _mtModel = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    readonly TextBox _hints = new() { Width = 330 };
    readonly ComboBox _demucs = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    readonly ComboBox _quality = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    readonly CheckBox _fallback = new() { Text = "If the GPU fails, finish the job on the CPU", AutoSize = true };
    readonly ComboBox _encoder = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    readonly NumericUpDown _vq;
    readonly ComboBox _abr = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 90 };
    readonly NumericUpDown _maxChars, _maxLines;
    readonly TextBox _out = new() { Width = 300 }, _models = new() { Width = 300 }, _cache = new() { Width = 300 };
    readonly CheckBox _openFolder = new() { Text = "Open the folder when an export finishes", AutoSize = true };
    readonly Label _gpuList = new() { AutoSize = true, MaximumSize = new Size(560, 0), Text = "Looking for GPUs..." };
    readonly Label _encList = new() { AutoSize = true, Tag = "muted", MaximumSize = new Size(560, 0), Text = "" };
    readonly Label _storage = new() { AutoSize = true, MaximumSize = new Size(560, 0) };
    readonly CheckBox _allowDownloads = new() { Text = "Allow downloading AI models from the internet", AutoSize = true };

    static void Select(ComboBox box, string value, string fallback) =>
        box.SelectedItem = box.Items.Cast<Choice>().FirstOrDefault(c => c.Value == value) ?? box.Items.Cast<Choice>().FirstOrDefault(c => c.Value == fallback) ?? box.Items[0];

    void UpdateStorage()
    {
        var root = AppPaths.DataRoot;
        var free = DataLocation.FreeBytes(root);
        var head = $"Engine, AI models, FFmpeg and cache are kept in:\n{root}\n";
        _storage.Text = head + $"{(free >= 0 ? Fmt.Bytes(free) : "?")} free on that drive. Measuring the size...";
        Task.Run(DataLocation.BytesToMove).ContinueWith(t =>
        {
            if (!IsDisposed && t.IsCompletedSuccessfully)
                BeginInvoke(() => _storage.Text = head + $"Using {Fmt.Bytes(t.Result)}, {(free >= 0 ? Fmt.Bytes(free) : "?")} free on that drive.");
        });
    }

    void MoveData()
    {
        using var f = new MoveDataForm();
        f.ShowDialog(this);
        UpdateStorage();
    }

    public SettingsForm() : base("Settings", 680, 820)
    {
        var s = AppSettings.Current;
        _allowDownloads.Checked = s.AllowModelDownloads;
        UpdateStorage();
        _threads = Num(0, Environment.ProcessorCount, s.CpuThreads);
        _beam = Num(1, 10, s.BeamSize);
        _vq = Num(10, 35, s.VideoQuality);
        _maxChars = Num(10, 80, s.MaxCharsPerLine);
        _maxLines = Num(1, 3, s.MaxLines);

        _device.Items.AddRange(new object[] { "Auto (best available)", "NVIDIA GPU (CUDA)", "GPU through DirectML (AMD / Intel / older NVIDIA)", "CPU only" });
        _device.SelectedIndex = s.Device switch { "cuda" => 1, "directml" => 2, "cpu" => 3, _ => 0 };
        foreach (var m in new[] { "tiny.en", "base.en", "small.en", "medium.en", "large-v3-turbo", "large-v3", "distil-large-v3" }) _whisper.Items.Add(ModelChoices.Short(m));
        Select(_whisper, s.WhisperModel, "small.en");
        foreach (var m in new[] { "small", "medium", "large-v3-turbo", "large-v3" }) _otherModel.Items.Add(ModelChoices.Short(m));
        Select(_otherModel, s.WhisperModelOther, "large-v3-turbo");
        _mtModel.Items.AddRange(new object[] { "Standard (fast, 1.8 GB)", "Large (better, 4.7 GB)" });
        _mtModel.SelectedIndex = s.TranslationModel == "m2m100_1.2B" ? 1 : 0;
        foreach (var l in Languages.SpeechChoices()) _speech.Items.Add(l);
        foreach (var l in Languages.TargetChoices()) _target.Items.Add(l);
        _speech.SelectedItem = _speech.Items.Cast<Lang>().FirstOrDefault(l => l.Code == s.SpeechLanguage) ?? _speech.Items[1];
        _target.SelectedItem = _target.Items.Cast<Lang>().FirstOrDefault(l => l.Code == s.SubtitleLanguage) ?? _target.Items[0];
        _compute.Items.AddRange(new object[] { new Choice("auto", "Automatic"), new Choice("int8", "Fast (less memory)"), new Choice("int8_float16", "Balanced (GPU)"),
            new Choice("float16", "Best quality (GPU)"), new Choice("float32", "Full precision (slow)") });
        Select(_compute, s.WhisperCompute, "auto");
        _hints.Text = s.SpellingHints;
        _demucs.Items.AddRange(new object[] { new Choice("htdemucs", "Standard (fast)"), new Choice("htdemucs_ft", "Fine-tuned (cleaner, 4x slower)"), new Choice("mdx_extra", "MDX (older recordings)") });
        Select(_demucs, s.DemucsModel, "htdemucs");
        _quality.Items.AddRange(new object[] { "Fast (1 pass)", "Better (2 passes)", "Best (4 passes, slow)" });
        _quality.SelectedIndex = s.DemucsShifts >= 4 ? 2 : s.DemucsShifts >= 2 ? 1 : 0;
        _fallback.Checked = s.FallbackToCpu;
        _encoder.Items.Add("Auto (GPU encoder if it works)");
        foreach (var e in FFmpeg.KnownEncoders) _encoder.Items.Add(FFmpeg.EncoderLabel(e));
        _encoder.SelectedIndex = s.VideoEncoder == "auto" ? 0 : Array.IndexOf(FFmpeg.KnownEncoders, s.VideoEncoder) + 1;
        if (_encoder.SelectedIndex < 0) _encoder.SelectedIndex = 0;
        _abr.Items.AddRange(new object[] { "128k", "160k", "192k", "256k", "320k" });
        _abr.SelectedItem = s.AudioBitrate;
        _out.Text = s.OutputFolder; _models.Text = s.ModelsFolder; _cache.Text = s.CacheFolder;
        _openFolder.Checked = s.OpenFolderWhenDone;

        Body.Controls.Add(Head("Processing device"));
        Body.Controls.Add(_gpuList);
        Body.Controls.Add(Row(L("Run AI on", 130), _device));
        Body.Controls.Add(Row(L("CPU threads", 130), _threads, L("0 = all")));
        Body.Controls.Add(_fallback);
        Body.Controls.Add(Row(Theme.Btn("Run benchmark...", (_, _) => new BenchmarkForm().ShowDialog(this)), Theme.Btn("AI engine setup...", (_, _) => new SetupForm().ShowDialog(this))));
        if (s.LastBenchmark.Length > 0) Body.Controls.Add(Note("Last benchmark: " + s.LastBenchmark));

        Body.Controls.Add(Head("Subtitles (Whisper)"));
        Body.Controls.Add(Row(L("Speech language", 130), _speech, L("beam"), _beam));
        Body.Controls.Add(Row(L("Subtitles in", 130), _target));
        Body.Controls.Add(Row(L("English model", 130), _whisper));
        Body.Controls.Add(Row(L("Precision", 130), _compute));
        Body.Controls.Add(Row(L("Other languages", 130), _otherModel));
        Body.Controls.Add(Note("English: Tiny/Base are fastest, Small is good, Medium is the most accurate. Urdu, Arabic and other languages need a bigger model: Large Turbo is the best balance (about 1.6 GB; a GPU with 4+ GB helps, the CPU works but is slower)."));
        Body.Controls.Add(Row(L("Translator", 130), _mtModel));
        Body.Controls.Add(Note("Used when the subtitles should be in a different language than the speech (M2M100 by Meta, MIT license, works offline). Roman Urdu works best when the speech is Urdu or Hindi; from other languages it is a beta."));
        Body.Controls.Add(Row(L("Spelling hints", 130), _hints));
        Body.Controls.Add(Note("Names or words Whisper should spell right, e.g. 'Ayesha, Karachi, TikTok'."));
        Body.Controls.Add(Row(L("Max chars/line", 130), _maxChars, L("lines"), _maxLines));

        Body.Controls.Add(Head("Music separation (Demucs)"));
        Body.Controls.Add(Row(L("Model", 130), _demucs, L("quality"), _quality));


        Body.Controls.Add(Head("Video export"));
        Body.Controls.Add(Row(L("Encoder", 130), _encoder, Theme.Btn("Test encoders", async (_, _) => await TestEncodersAsync())));
        Body.Controls.Add(_encList);
        Body.Controls.Add(Row(L("Quality", 130), _vq, L("lower = better, 18-23 is normal"), L("audio"), _abr));

        Body.Controls.Add(Head("Storage and offline use"));
        Body.Controls.Add(_storage);
        Body.Controls.Add(Row(Theme.Btn("Move to another drive...", (_, _) => MoveData()), Theme.Btn("AI models...", (_, _) => { using var f = new ModelsForm(); f.ShowDialog(this); UpdateStorage(); })));
        Body.Controls.Add(_allowDownloads);
        Body.Controls.Add(Note("Turn this off to work fully offline: the app then never goes online for models, and tells you if one is missing."));

        Body.Controls.Add(Head("Folders"));
        Body.Controls.Add(Row(L("Save exports to", 130), _out, Browse(_out)));
        Body.Controls.Add(Note("Empty = next to the original video."));
        Body.Controls.Add(Row(L("AI models", 130), _models, Browse(_models)));
        Body.Controls.Add(Note("Empty = inside the storage folder above."));
        Body.Controls.Add(Row(L("Cache", 130), _cache, Browse(_cache)));
        Body.Controls.Add(_openFolder);
        Load += async (_, _) => await DetectAsync();
    }

    Button Browse(TextBox t) => Theme.Btn("...", (_, _) =>
    {
        using var d = new FolderBrowserDialog { SelectedPath = t.Text };
        if (d.ShowDialog(this) == DialogResult.OK) t.Text = d.SelectedPath;
    }, width: 34);

    async Task DetectAsync()
    {
        try
        {
            var gpus = await GpuDetect.DetectAsync(CancellationToken.None);
            var (flavor, why) = GpuDetect.Recommend(gpus);
            _gpuList.Text = (gpus.Count == 0 ? "No GPU found." : "Found: " + string.Join("; ", gpus)) +
                $"\nRecommended: {flavor.ToUpperInvariant()}. {why}" +
                (AppSettings.Current.EngineFlavor.Length > 0 ? $"\nInstalled AI engine: {AppSettings.Current.EngineFlavor.ToUpperInvariant()}" : "\nAI engine not installed yet.");
        }
        catch (Exception ex) { _gpuList.Text = "GPU detection failed: " + ex.Message; }
        if (FFmpeg.FindFfmpeg() != null) await TestEncodersAsync();
    }

    async Task TestEncodersAsync()
    {
        try
        {
            _encList.Text = "Testing encoders...";
            var ok = await FFmpeg.WorkingEncodersAsync(CancellationToken.None, refresh: true);
            _encList.Text = "Working on this PC: " + (ok.Count == 0 ? "none" : string.Join(", ", ok.Select(FFmpeg.EncoderLabel)));
        }
        catch (Exception ex) { _encList.Text = ex.Message; }
    }

    protected override bool OnOk()
    {
        var s = AppSettings.Current;
        s.Device = _device.SelectedIndex switch { 1 => "cuda", 2 => "directml", 3 => "cpu", _ => "auto" };
        if (s.Device == "cuda" && s.EngineFlavor is "directml" or "cpu")
            MessageBox.Show(this, $"The installed AI engine is the {s.EngineFlavor.ToUpperInvariant()} version, which cannot use CUDA. Reinstall it as CUDA in 'AI engine setup'.", "Settings");
        if (s.Device == "directml" && s.EngineFlavor is "cuda" or "cpu")
            MessageBox.Show(this, $"The installed AI engine is the {s.EngineFlavor.ToUpperInvariant()} version. Reinstall it as DirectML in 'AI engine setup' to use DirectML.", "Settings");
        s.CpuThreads = (int)_threads.Value;
        s.FallbackToCpu = _fallback.Checked;
        s.WhisperModel = ((Choice)_whisper.SelectedItem!).Value;
        s.WhisperCompute = ((Choice)_compute.SelectedItem!).Value;
        s.BeamSize = (int)_beam.Value;
        s.SpeechLanguage = ((Lang)_speech.SelectedItem!).Code;
        s.SubtitleLanguage = ((Lang)_target.SelectedItem!).Code;
        s.WhisperModelOther = ((Choice)_otherModel.SelectedItem!).Value;
        s.TranslationModel = _mtModel.SelectedIndex == 1 ? "m2m100_1.2B" : "m2m100_418M";
        s.SpellingHints = _hints.Text.Trim();
        s.MaxCharsPerLine = (int)_maxChars.Value;
        s.MaxLines = (int)_maxLines.Value;
        s.DemucsModel = ((Choice)_demucs.SelectedItem!).Value;
        s.DemucsShifts = _quality.SelectedIndex switch { 2 => 4, 1 => 2, _ => 1 };
        s.VideoEncoder = _encoder.SelectedIndex <= 0 ? "auto" : FFmpeg.KnownEncoders[_encoder.SelectedIndex - 1];
        s.VideoQuality = (int)_vq.Value;
        s.AudioBitrate = (string)_abr.SelectedItem!;
        s.OutputFolder = _out.Text.Trim();
        s.ModelsFolder = _models.Text.Trim();
        s.CacheFolder = _cache.Text.Trim();
        s.OpenFolderWhenDone = _openFolder.Checked;
        s.AllowModelDownloads = _allowDownloads.Checked;
        s.Save();
        return true;
    }
}

// ------------------------------------------------------------------------------------------------

public sealed class BenchmarkForm : DialogBase
{
    readonly ListView _list = new() { View = View.Details, FullRowSelect = true, Width = 600, Height = 260 };
    readonly Label _summary = new() { AutoSize = true, MaximumSize = new Size(600, 0), Text = "" };
    readonly CheckBox _models = new() { Text = "Also test the real AI models (downloads two small models the first time, 220 MB)", AutoSize = true, Checked = true };
    readonly ProgressBar _bar = new() { Width = 600, Height = 8 };
    readonly Label _step = new() { AutoSize = true, Tag = "muted" };
    Button? _run, _apply;
    string? _best;
    CancellationTokenSource? _cts;

    public BenchmarkForm() : base("GPU and speed test", 680, 620, okCancel: false)
    {
        _list.Columns.Add("Test", 240);
        _list.Columns.Add("Device", 200);
        _list.Columns.Add("Result", 150);
        Body.Controls.Add(Note("Measures how fast this PC runs the AI (CPU, NVIDIA CUDA, DirectML) and the video encoders, then suggests the best settings."));
        Body.Controls.Add(_models);
        _run = Theme.Btn("Start benchmark", async (_, _) => await RunAsync(), primary: true);
        _apply = Theme.Btn("Use the fastest device", (_, _) => Apply());
        _apply.Enabled = false;
        Body.Controls.Add(Row(_run, _apply));
        Body.Controls.Add(_bar);
        Body.Controls.Add(_step);
        Body.Controls.Add(_list);
        Body.Controls.Add(_summary);
        FormClosing += (_, _) => _cts?.Cancel();
    }

    void Add(string test, string device, string result, Color? c = null)
    {
        var it = new ListViewItem(new[] { test, device, result }) { ForeColor = c ?? Theme.Text };
        _list.Items.Add(it);
    }

    async Task RunAsync()
    {
        _run!.Enabled = false;
        _list.Items.Clear();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var prog = new Progress<(double, string)>(x => { _bar.Value = (int)Math.Clamp(x.Item1, 0, 100); _step.Text = x.Item2; });
        var summary = new List<string>();
        try
        {
            var gpus = await GpuDetect.DetectAsync(ct);
            foreach (var g in gpus) Add("GPU found", g.Name, g.MemoryGb > 0 ? $"{g.MemoryGb:0.#} GB" : g.Vendor, Theme.Muted);

            if (Engine.Installed)
            {
                var args = new List<string> { "benchmark", "--model-dir", AppPaths.ModelsDir };
                if (_models.Checked) args.Add("--models");
                if (AppSettings.Current.CpuThreads > 0) args.AddRange(new[] { "--threads", AppSettings.Current.CpuThreads.ToString() });
                var res = await Engine.RunAsync(args, prog, ct);
                var labels = new Dictionary<string, string>();
                double cpuScore = 0;
                foreach (var r in res.GetProperty("results").EnumerateArray())
                    if (r.GetProperty("device").GetString() == "cpu" && r.TryGetProperty("gflops", out var cg)) cpuScore = cg.GetDouble();
                foreach (var r in res.GetProperty("results").EnumerateArray())
                {
                    var id = r.GetProperty("device").GetString()!;
                    var dev = r.TryGetProperty("label", out var lb) ? lb.GetString()! : id;
                    labels[id] = dev;
                    if (r.TryGetProperty("error", out var err)) { Add("Speed test", dev, "did not work", Theme.Bad); Log.Write($"Benchmark {id}: {err.GetString()}"); continue; }
                    var score = r.GetProperty("gflops").GetDouble();
                    Add("Raw speed", dev, id == "cpu" || cpuScore <= 0 ? "baseline" : $"{score / cpuScore:0.#}x the CPU");
                    if (r.TryGetProperty("demucs_speed_x", out var dx)) Add("Music separation (Demucs)", dev, $"{dx.GetDouble():0.0}x real time", dx.GetDouble() >= 1 ? Theme.Good : Theme.Warn);
                    if (r.TryGetProperty("demucs_error", out var de)) { Add("Music separation (Demucs)", dev, "did not work", Theme.Bad); Log.Write($"Benchmark Demucs {id}: {de.GetString()}"); }
                }
                foreach (var w in res.GetProperty("whisper").EnumerateArray())
                {
                    var wid = w.GetProperty("device").GetString()!;
                    if (w.TryGetProperty("error", out var err)) { Add("Subtitles (Whisper)", labels.GetValueOrDefault(wid, wid), "did not work", Theme.Bad); Log.Write($"Benchmark Whisper {wid}: {err.GetString()}"); continue; }
                    Add($"Subtitles ({ModelNames.Friendly(w.GetProperty("model").GetString()!)})", w.GetProperty("label").GetString()!, $"~{w.GetProperty("estimated_speed_x").GetDouble():0.#}x real time", Theme.Good);
                }
                _best = res.TryGetProperty("best_device", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
                if (_best != null) summary.Add($"the fastest for AI is {labels.GetValueOrDefault(_best, _best)}");
            }
            else Add("AI engine", "-", "not installed (Settings > AI engine setup)", Theme.Warn);

            if (FFmpeg.FindFfmpeg() != null)
            {
                foreach (var enc in await FFmpeg.WorkingEncodersAsync(ct, refresh: true))
                {
                    _step.Text = "Testing video encoder " + enc;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var args = new List<string> { "-hide_banner", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=1080x1920:r=30:d=6" };
                    args.AddRange(FFmpeg.EncoderArgs(enc, 21));
                    args.AddRange(new[] { "-pix_fmt", "yuv420p", "-f", "null", "-" });
                    var r = await ProcessRunner.RunAsync(FFmpeg.Exe, args, ct);
                    sw.Stop();
                    if (r.ExitCode == 0) Add("Video export 1080x1920", FFmpeg.EncoderLabel(enc), $"{180 / sw.Elapsed.TotalSeconds:0} fps");
                    else Add("Video export", FFmpeg.EncoderLabel(enc), "failed", Theme.Bad);
                }
            }
            _bar.Value = 100;
            _step.Text = "Done";
            _summary.Text = summary.Count > 0 ? "Result: " + string.Join(", ", summary) + "." : "";
            AppSettings.Current.LastBenchmark = $"{DateTime.Now:yyyy-MM-dd}: " + string.Join("; ", _list.Items.Cast<ListViewItem>().Where(i => i.ForeColor != Theme.Muted).Select(i => $"{i.SubItems[0].Text} on {i.SubItems[1].Text} = {i.SubItems[2].Text}").Take(6));
            AppSettings.Current.Save();
            _apply!.Enabled = _best != null;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _step.Text = "Benchmark failed: " + ex.Message; }
        finally { _run.Enabled = true; }
    }

    void Apply()
    {
        if (_best == null) return;
        AppSettings.Current.Device = _best.Split(':')[0];
        AppSettings.Current.Save();
        MessageBox.Show(this, $"AI device set to {AppSettings.Current.Device.ToUpperInvariant()}.", Text);
    }
}

// ------------------------------------------------------------------------------------------------
