using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace VideoEditor;

public sealed class MainForm : Form
{
    readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Bg };
    readonly JobQueue _jobs;
    VideoProject? _project;
    SubtitleStyle _style = AppSettings.Current.Style.Clone();
    bool _webReady;
    double _playerTime;

    // undo / redo of subtitle edits
    readonly Stack<string> _undo = new(), _redo = new();

    // controls
    readonly DataGridView _grid = new() { Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToResizeRows = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = true, AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells };
    readonly ComboBox _modelBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    readonly ComboBox _speechBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    readonly ComboBox _targetBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    readonly Label _langHint = new() { AutoSize = true, Tag = "muted", MaximumSize = new Size(440, 0) };
    Button? _generateBtn, _separateBtn;
    readonly ComboBox _styleBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    readonly CheckBox _cleanVoice = new() { Text = "Clean voice first (better with loud music)", AutoSize = true };
    readonly CheckBox _reel = new() { Text = "Reel captions (few words at a time)", AutoSize = true };
    readonly NumericUpDown _reelWords = new() { Minimum = 1, Maximum = 8, Width = 50 };
    readonly Label _subInfo = new() { AutoSize = true, Tag = "muted", Text = "Open a video, then click Generate subtitles." };
    readonly TrackBar _voiceBar = new() { Minimum = 0, Maximum = 200, TickFrequency = 25, Width = 260, Value = 100 };
    readonly TrackBar _musicBar = new() { Minimum = 0, Maximum = 150, TickFrequency = 25, Width = 260, Value = 25 };
    readonly Label _voiceVal = new() { AutoSize = true }, _musicVal = new() { AutoSize = true };
    readonly CheckBox _livePreview = new() { Text = "Hear the new mix in the player", AutoSize = true };
    readonly Label _stemInfo = new() { AutoSize = true, Tag = "muted", MaximumSize = new Size(420, 0), Text = "Step 1: separate the voice and the music (AI, runs once per video)." };
    readonly ComboBox _fxPreset = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    readonly TrackBar _fxPitch = new() { Minimum = -12, Maximum = 12, Width = 200, Value = 0, TickStyle = TickStyle.None };
    readonly Label _fxPitchVal = new() { AutoSize = true, Margin = new Padding(3, 12, 3, 3) };
    readonly CheckBox _fxEnhance = new() { Text = "Clean up the voice (less noise and hum, clearer words)", AutoSize = true };
    readonly ComboBox _fxMood = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    readonly ComboBox _fxAi = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    readonly Label _fxInfo = new() { AutoSize = true, Tag = "muted", MaximumSize = new Size(420, 0) };
    TableLayoutPanel? _fxPitchRow;
    bool _fxLoading;
    readonly ComboBox _audioSource = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    readonly ComboBox _audioFormat = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330 };
    readonly ListView _jobList = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false };
    readonly TextBox _log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9f) };
    readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft, Text = "Ready" };
    readonly ToolStripStatusLabel _engineStatus = new() { Text = "" };
    readonly ToolStripProgressBar _statusBar = new() { Width = 160, Visible = false };
    readonly ToolStripStatusLabel _statusPct = new() { Visible = false, Width = 44 };
    readonly Panel _pageHost = new() { Dock = DockStyle.Fill };
    readonly FlowLayoutPanel _tabStrip = new() { Dock = DockStyle.Top, Height = 40, Padding = new Padding(6, 6, 6, 0), BackColor = Theme.Panel };
    readonly Dictionary<string, Control> _pages = new();
    readonly Dictionary<string, Button> _tabButtons = new();
    ToolStripMenuItem _recentMenu = new("Open recent");

    public MainForm()
    {
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = AppTitle;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Size = new Size(1440, 880);
        MinimumSize = new Size(1000, 640);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        AllowDrop = true;
        _jobs = new JobQueue(SynchronizationContext.Current!);

        BuildMenu();
        BuildLayout();
        Theme.Apply(this);
        Log.Line += l => BeginInvokeSafe(() =>
        {
            if (_log.TextLength > 400_000) _log.Text = _log.Text[^200_000..];
            _log.AppendText(l + Environment.NewLine);
        });
        _jobs.Changed += OnJobChanged;
        _jobs.Failed += (j, ex) =>
        {
            if (ex is ModelMissingException)
            {
                if (MessageBox.Show(this, ex.Message + "\n\nOpen the AI models window now?", j.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    OpenModels();
            }
            else ErrorDialog.Show(this, j.Name + " failed", ex.Message);
        };
        _jobs.Warning += w => SetStatus(w, Theme.Warn);
        DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) => { if (e.Data?.GetData(DataFormats.FileDrop) is string[] f && f.Length > 0) _ = OpenFileAsync(f[0]); };
        RestoreWindow();
        Load += async (_, _) => await OnLoadAsync();
        FormClosing += (_, e) =>
        {
            if (_jobs.Jobs.Any(j => j.Status == "Running") &&
                MessageBox.Show(this, "A job is still running. Stop it and close?", "Video Editor", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            { e.Cancel = true; return; }
            foreach (var j in _jobs.Jobs) _jobs.Cancel(j);
            AppSettings.Current.Style = _style.Clone();
            AppSettings.Current.WindowMaximized = WindowState == FormWindowState.Maximized;
            var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            AppSettings.Current.WindowBounds = new[] { b.X, b.Y, b.Width, b.Height };
            AppSettings.Current.Save();
        };
    }

    // ------------------------------------------------------------------ layout

    void BuildMenu()
    {
        var ms = new MenuStrip { Renderer = new Theme.DarkRenderer(), BackColor = Theme.Panel, ForeColor = Theme.Text };
        var file = new ToolStripMenuItem("File");
        file.DropDownItems.Add(Item("Open video...", Keys.Control | Keys.O, (_, _) => OpenDialog()));
        file.DropDownItems.Add(_recentMenu);
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(Item("Import subtitles (.srt, .vtt)...", Keys.Control | Keys.I, (_, _) => ImportSubtitles()));
        var exp = new ToolStripMenuItem("Save subtitles as");
        exp.DropDownItems.Add(Item("SubRip (.srt)", Keys.Control | Keys.S, (_, _) => SaveSubtitles("srt")));
        exp.DropDownItems.Add(Item("WebVTT (.vtt)", Keys.None, (_, _) => SaveSubtitles("vtt")));
        exp.DropDownItems.Add(Item("Styled (.ass)", Keys.None, (_, _) => SaveSubtitles("ass")));
        exp.DropDownItems.Add(Item("Plain text (.txt)", Keys.None, (_, _) => SaveSubtitles("txt")));
        file.DropDownItems.Add(exp);
        file.DropDownItems.Add(Item("Export video...", Keys.Control | Keys.E, (_, _) => ExportVideoDialog()));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(Item("Exit", Keys.Alt | Keys.F4, (_, _) => Close()));

        var edit = new ToolStripMenuItem("Edit");
        edit.DropDownItems.Add(Item("Undo", Keys.Control | Keys.Z, (_, _) => Undo()));
        edit.DropDownItems.Add(Item("Redo", Keys.Control | Keys.Y, (_, _) => Redo()));
        edit.DropDownItems.Add(new ToolStripSeparator());
        edit.DropDownItems.Add(Item("Add subtitle at play position", Keys.Control | Keys.N, (_, _) => AddCue()));
        edit.DropDownItems.Add(Item("Split subtitle", Keys.Control | Keys.K, (_, _) => SplitCue()));
        edit.DropDownItems.Add(Item("Merge with next", Keys.Control | Keys.M, (_, _) => MergeCues()));
        edit.DropDownItems.Add(Item("Delete subtitle", Keys.Control | Keys.Delete, (_, _) => DeleteCues()));
        edit.DropDownItems.Add(Item("Shift all times...", Keys.Control | Keys.T, (_, _) => ShiftTimes()));
        edit.DropDownItems.Add(Item("Find and replace...", Keys.Control | Keys.H, (_, _) => FindReplace()));
        edit.DropDownItems.Add(Item("Set start to play position", Keys.Control | Keys.OemOpenBrackets, (_, _) => SetTimeFromPlayer(true)));
        edit.DropDownItems.Add(Item("Set end to play position", Keys.Control | Keys.OemCloseBrackets, (_, _) => SetTimeFromPlayer(false)));

        var tools = new ToolStripMenuItem("Tools");
        tools.DropDownItems.Add(Item("Settings...", Keys.Control | Keys.Oemcomma, (_, _) => OpenSettings()));
        tools.DropDownItems.Add(Item("GPU and speed test (benchmark)...", Keys.Control | Keys.B, (_, _) => new BenchmarkForm().ShowDialog(this)));
        tools.DropDownItems.Add(Item("AI engine and FFmpeg setup...", Keys.None, (_, _) => OpenSetup()));
        tools.DropDownItems.Add(Item("AI models (download for offline use)...", Keys.None, (_, _) => OpenModels()));
        tools.DropDownItems.Add(new ToolStripSeparator());
        tools.DropDownItems.Add(Item("Open output folder", Keys.None, (_, _) => { if (_project != null) OpenFolder(AppPaths.OutputDirFor(_project.Path)); }));
        tools.DropDownItems.Add(Item("Open logs folder", Keys.None, (_, _) => OpenFolder(AppPaths.LogDir)));
        tools.DropDownItems.Add(Item("Clear cache (separated audio, previews)", Keys.None, (_, _) => ClearCache()));

        var help = new ToolStripMenuItem("Help");
        help.DropDownItems.Add(Item("Keyboard shortcuts", Keys.F1, (_, _) => MessageBox.Show(this,
            "Space  play / pause (in the player)\nLeft / Right  back / forward 5 s (Shift = 1 s)\nCtrl+O  open video\nCtrl+N  add subtitle\nCtrl+K  split\nCtrl+M  merge with next\nCtrl+Del  delete\nCtrl+[ / Ctrl+]  set start / end to play position\nCtrl+Z / Ctrl+Y  undo / redo\nCtrl+E  export video\nCtrl+S  save .srt\nCtrl+B  benchmark",
            "Keyboard shortcuts")));
        help.DropDownItems.Add(Item("What's new", Keys.None, (_, _) => { using var f = new WhatsNewForm(false); f.ShowDialog(this); }));
        help.DropDownItems.Add(Item("About and licenses", Keys.None, (_, _) => { using var f = new AboutForm(); f.ShowDialog(this); }));

        ms.Items.AddRange(new ToolStripItem[] { file, edit, tools, help });
        MainMenuStrip = ms;
        Controls.Add(ms);
    }

    static string AppTitle => $"Video Editor {AboutForm.Version}";

    static ToolStripMenuItem Item(string text, Keys keys, EventHandler click)
    {
        var i = new ToolStripMenuItem(text, null, click) { ForeColor = Theme.Text };
        if (keys != Keys.None) { i.ShortcutKeys = keys; i.ShowShortcutKeys = true; i.ShortcutKeyDisplayString = KeyText(keys); }
        return i;
    }

    /// <summary>"Ctrl+," instead of Windows' internal key names such as "Ctrl+Oemcomma".</summary>
    public static string KeyText(Keys keys)
    {
        var parts = new List<string>();
        if (keys.HasFlag(Keys.Control)) parts.Add("Ctrl");
        if (keys.HasFlag(Keys.Shift)) parts.Add("Shift");
        if (keys.HasFlag(Keys.Alt)) parts.Add("Alt");
        var k = keys & Keys.KeyCode;
        parts.Add(k switch
        {
            Keys.Oemcomma => ",",
            Keys.OemPeriod => ".",
            Keys.OemOpenBrackets => "[",
            Keys.OemCloseBrackets => "]",
            Keys.OemMinus => "-",
            Keys.Oemplus => "+",
            Keys.OemQuestion => "/",
            Keys.OemSemicolon => ";",
            Keys.Delete => "Del",
            Keys.Next => "Page Down",
            Keys.PageUp => "Page Up",
            >= Keys.D0 and <= Keys.D9 => ((int)(k - Keys.D0)).ToString(),
            _ => k.ToString(),
        });
        return string.Join("+", parts);
    }

    void BuildLayout()
    {
        var split = new SplitContainer { Dock = DockStyle.Fill, BackColor = Theme.Line, SplitterWidth = 4, FixedPanel = FixedPanel.Panel2 };
        split.Panel1.BackColor = Theme.Bg;
        split.Panel2.BackColor = Theme.Bg;
        split.Panel1.Controls.Add(_web);
        split.Panel2.Controls.Add(_pageHost);
        split.Panel2.Controls.Add(_tabStrip);
        Controls.Add(split);
        split.BringToFront();
        // sizes are in 96-dpi units and scaled to the screen (150% scaling = 1.5x)
        int D(int v) => LogicalToDeviceUnits(v);
        split.Panel1MinSize = D(300);
        split.Panel2MinSize = D(400);
        Shown += (_, _) =>
        {
            var w = Math.Clamp(D(AppSettings.Current.RightPanelWidth), D(400), Math.Max(D(400), ClientSize.Width - D(320)));
            try { split.SplitterDistance = Math.Max(D(300), ClientSize.Width - w - split.SplitterWidth); } catch { }
        };
        split.SplitterMoved += (_, _) => AppSettings.Current.RightPanelWidth = (int)(split.Panel2.Width * 96.0 / DeviceDpi);
        _pageHost.Resize += (_, _) =>
        {
            var max = Math.Max(D(200), _pageHost.ClientSize.Width - D(40));
            _langHint.MaximumSize = new Size(max, 0);
            _subInfo.MaximumSize = new Size(max, 0);
        };

        AddPage("Subtitles", BuildSubtitlesPage());
        AddPage("Music & audio", BuildAudioPage());
        AddPage("Jobs", BuildJobsPage());
        AddPage("Log", _log);
        ShowPage("Subtitles");

        var ss = new StatusStrip { Renderer = new Theme.DarkRenderer(), BackColor = Theme.Panel, ForeColor = Theme.Text, SizingGrip = true };
        ss.Items.AddRange(new ToolStripItem[] { _status, _statusBar, _statusPct, _engineStatus });
        Controls.Add(ss);
    }

    void AddPage(string name, Control page)
    {
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        _pageHost.Controls.Add(page);
        _pages[name] = page;
        var b = new Button { Text = name, AutoSize = true, Height = 30, FlatStyle = FlatStyle.Flat, Margin = new Padding(2, 0, 2, 0), Padding = new Padding(10, 0, 10, 0), UseMnemonic = false };
        b.FlatAppearance.BorderSize = 0;
        b.Click += (_, _) => ShowPage(name);
        _tabButtons[name] = b;
        _tabStrip.Controls.Add(b);
    }

    void ShowPage(string name)
    {
        foreach (var (k, p) in _pages) p.Visible = k == name;
        foreach (var (k, b) in _tabButtons)
        {
            b.BackColor = k == name ? Theme.Bg : Theme.Panel;
            b.ForeColor = k == name ? Theme.Text : Theme.Muted;
        }
    }

    Control BuildSubtitlesPage()
    {
        var root = new TableLayoutPanel { ColumnCount = 1, RowCount = 3, Padding = new Padding(10) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var top = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = true };
        _generateBtn = Theme.Btn("Generate subtitles", (_, _) => GenerateSubtitles(), primary: true);
        top.Controls.Add(_generateBtn);
        top.Controls.Add(Theme.Lbl("Model"));
        top.Controls.Add(_modelBox);
        top.SetFlowBreak(_modelBox, true);
        top.Controls.Add(Theme.Lbl("Speech"));
        foreach (var l in Languages.SpeechChoices()) _speechBox.Items.Add(l);
        top.Controls.Add(_speechBox);
        top.Controls.Add(Theme.Lbl("Subtitles in"));
        foreach (var l in Languages.TargetChoices()) _targetBox.Items.Add(l);
        top.Controls.Add(_targetBox);
        top.SetFlowBreak(_targetBox, true);
        top.Controls.Add(_langHint);
        top.SetFlowBreak(_langHint, true);
        LoadLanguageControls();
        _speechBox.SelectedIndexChanged += (_, _) => { if (_loadingLang) return; AppSettings.Current.SpeechLanguage = ((Lang)_speechBox.SelectedItem!).Code; AppSettings.Current.Save(); LoadLanguageControls(); };
        _targetBox.SelectedIndexChanged += (_, _) => { if (_loadingLang) return; AppSettings.Current.SubtitleLanguage = ((Lang)_targetBox.SelectedItem!).Code; AppSettings.Current.Save(); UpdateLangHint(); };
        _modelBox.SelectedIndexChanged += (_, _) =>
        {
            if (_loadingLang || _modelBox.SelectedItem is not Choice c) return;
            var m = c.Value;
            if (AppSettings.Current.SpeechLanguage == "en") AppSettings.Current.WhisperModel = m; else AppSettings.Current.WhisperModelOther = m;
            AppSettings.Current.Save();
            UpdateLangHint();
        };
        _cleanVoice.Checked = AppSettings.Current.CleanVoiceBeforeSubtitles;
        _cleanVoice.CheckedChanged += (_, _) => { AppSettings.Current.CleanVoiceBeforeSubtitles = _cleanVoice.Checked; AppSettings.Current.Save(); };
        top.Controls.Add(_cleanVoice);
        top.SetFlowBreak(_cleanVoice, true);

        top.Controls.Add(Theme.Lbl("Style"));
        foreach (var p in SubtitleStyle.Presets()) _styleBox.Items.Add(p);
        _styleBox.Items.Add(new SubtitleStyle { Name = "Custom" });
        SelectStyleInBox();
        _styleBox.SelectedIndexChanged += (_, _) =>
        {
            if (_styleBox.SelectedItem is SubtitleStyle s && s.Name != "Custom" && s.Name != _style.Name)
            {
                var reelBefore = _style.ReelMode;
                _style = s.Clone();
                _reel.Checked = _style.ReelMode;
                OnStyleChanged(reelBefore != _style.ReelMode);
            }
        };
        top.Controls.Add(_styleBox);
        top.Controls.Add(Theme.Btn("Edit style...", (_, _) => EditStyle()));
        top.SetFlowBreak(top.Controls[^1], true);
        _reel.Checked = _style.ReelMode;
        _reel.CheckedChanged += (_, _) => { if (_style.ReelMode == _reel.Checked) return; _style.ReelMode = _reel.Checked; OnStyleChanged(true); };
        top.Controls.Add(_reel);
        top.Controls.Add(Theme.Lbl("words"));
        _reelWords.Value = Math.Clamp(AppSettings.Current.ReelWordsPerCaption, 1, 8);
        _reelWords.ValueChanged += (_, _) => { AppSettings.Current.ReelWordsPerCaption = (int)_reelWords.Value; if (_style.ReelMode) OnStyleChanged(true); };
        top.Controls.Add(_reelWords);
        top.SetFlowBreak(_reelWords, true);
        top.Controls.Add(_subInfo);
        root.Controls.Add(top);

        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "n", HeaderText = "#", Width = 40, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "start", HeaderText = "Start", Width = 78 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "end", HeaderText = "End", Width = 78 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "text", HeaderText = "Text", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, DefaultCellStyle = new DataGridViewCellStyle { WrapMode = DataGridViewTriState.True } });
        _grid.CellBeginEdit += (_, _) => PushUndo();
        _grid.CellEndEdit += OnCellEdited;
        _grid.SelectionChanged += (_, _) => OnGridSelection();
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0 && _project != null && e.RowIndex < _project.Cues.Count) Post(new { type = "seek", t = _project.Cues[e.RowIndex].Start + 0.01 }); };
        root.Controls.Add(_grid);

        var bottom = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        bottom.Controls.Add(Theme.Btn("Add", (_, _) => AddCue()));
        bottom.Controls.Add(Theme.Btn("Split", (_, _) => SplitCue()));
        bottom.Controls.Add(Theme.Btn("Merge", (_, _) => MergeCues()));
        bottom.Controls.Add(Theme.Btn("Delete", (_, _) => DeleteCues()));
        bottom.Controls.Add(Theme.Btn("Shift times", (_, _) => ShiftTimes()));
        bottom.Controls.Add(Theme.Btn("Save .srt", (_, _) => SaveSubtitles("srt")));
        bottom.Controls.Add(Theme.Btn("Burn into video", (_, _) => ExportVideoDialog(burn: true), primary: true));
        root.Controls.Add(bottom);
        return root;
    }

    Control BuildAudioPage()
    {
        var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(12) };
        root.Controls.Add(Theme.Lbl("Background music", title: true));
        root.Controls.Add(_stemInfo);
        _separateBtn = Theme.Btn("Separate voice and music", (_, _) => SeparateStems(), primary: true);
        root.Controls.Add(_separateBtn);

        root.Controls.Add(Theme.Lbl("Step 2: choose the levels", title: false));
        var presets = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        presets.Controls.Add(Theme.Btn("Remove music", (_, _) => SetLevels(100, 0)));
        presets.Controls.Add(Theme.Btn("Quieter music", (_, _) => SetLevels(100, 25)));
        presets.Controls.Add(Theme.Btn("Louder voice", (_, _) => SetLevels(140, 60)));
        presets.Controls.Add(Theme.Btn("Music only (no voice)", (_, _) => SetLevels(0, 100)));
        presets.Controls.Add(Theme.Btn("Original", (_, _) => SetLevels(100, 100)));
        root.Controls.Add(presets);

        TableLayoutPanel Slider(string name, TrackBar bar, Label val)
        {
            var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 3 };
            t.Controls.Add(new Label { Text = name, AutoSize = true, MinimumSize = new Size(60, 0), Margin = new Padding(3, 12, 3, 3) }, 0, 0);
            bar.TickStyle = TickStyle.None;
            t.Controls.Add(bar, 1, 0);
            val.Margin = new Padding(3, 12, 3, 3);
            t.Controls.Add(val, 2, 0);
            return t;
        }
        root.Controls.Add(Slider("Voice", _voiceBar, _voiceVal));
        root.Controls.Add(Slider("Music", _musicBar, _musicVal));
        _voiceBar.ValueChanged += (_, _) => OnLevelsChanged();
        _musicBar.ValueChanged += (_, _) => OnLevelsChanged();
        _livePreview.CheckedChanged += (_, _) =>
        {
            if (_livePreview.Checked && _project?.HasStems != true)
            {
                _livePreview.Checked = false;
                SetStatus("Separate the voice and music first (Step 1), then the new mix can be heard.", Theme.Warn);
                return;
            }
            SendMix();
        };
        root.Controls.Add(_livePreview);
        OnLevelsChanged();
        root.Controls.Add(new Label { Height = 14 });
        root.Controls.Add(Theme.Lbl("Voice effects", title: true));
        root.Controls.Add(Theme.Lbl("Make the voice clearer or change it. With the voice and music separated, the effect goes on the voice only.", muted: true));
        root.Controls.Add(_fxEnhance);
        var fxRow = new FlowLayoutPanel { AutoSize = true };
        fxRow.Controls.Add(Theme.Lbl("Filter"));
        foreach (var fp in VoiceFx.Presets) _fxPreset.Items.Add(new Choice(fp.Id, fp.Label));
        _fxPreset.SelectedIndex = 0;
        fxRow.Controls.Add(_fxPreset);
        root.Controls.Add(fxRow);
        var moodRow = new FlowLayoutPanel { AutoSize = true };
        moodRow.Controls.Add(Theme.Lbl("Mood"));
        foreach (var mo in VoiceFx.Moods) _fxMood.Items.Add(new Choice(mo.Id, mo.Label));
        _fxMood.SelectedIndex = 0;
        moodRow.Controls.Add(_fxMood);
        root.Controls.Add(moodRow);
        _fxPitchRow = Slider("Pitch", _fxPitch, _fxPitchVal);
        root.Controls.Add(_fxPitchRow);
        var aiRow = new FlowLayoutPanel { AutoSize = true };
        aiRow.Controls.Add(Theme.Lbl("AI voice"));
        _fxAi.Items.Add(new Choice("", "Off (keep the real voice)"));
        foreach (var av in AiVoices.All) _fxAi.Items.Add(new Choice(av.Id, av.Label));
        _fxAi.SelectedIndex = 0;
        aiRow.Controls.Add(_fxAi);
        root.Controls.Add(aiRow);
        root.Controls.Add(_fxInfo);
        var fxButtons = new FlowLayoutPanel { AutoSize = true };
        fxButtons.Controls.Add(Theme.Btn("Listen: 12 s from the play position", (_, _) => PreviewVoiceFx()));
        fxButtons.Controls.Add(Theme.Btn("Reset", (_, _) => { _fxEnhance.Checked = false; _fxPreset.SelectedIndex = 0; _fxMood.SelectedIndex = 0; _fxPitch.Value = 0; _fxAi.SelectedIndex = 0; }));
        root.Controls.Add(fxButtons);
        _fxEnhance.CheckedChanged += (_, _) => OnFxChanged();
        _fxPreset.SelectedIndexChanged += (_, _) => OnFxChanged();
        _fxMood.SelectedIndexChanged += (_, _) => OnFxChanged();
        _fxPitch.ValueChanged += (_, _) => OnFxChanged();
        _fxAi.SelectionChangeCommitted += (_, _) => OnAiVoicePicked();
        OnFxChanged();

        root.Controls.Add(new Label { Height = 8 });
        root.Controls.Add(Theme.Btn("Export video with this audio", (_, _) => ExportVideoDialog(music: true), primary: true));

        root.Controls.Add(new Label { Height = 14 });
        root.Controls.Add(Theme.Lbl("Extract audio", title: true));
        _audioSource.Items.AddRange(new object[] { "Original sound", "Voice only", "Music only", "New mix (levels above)" });
        root.Controls.Add(Theme.Lbl("The voice effect above is used too (not for \"Music only\").", muted: true));
        _audioSource.SelectedIndex = 0;
        foreach (var f in FFmpeg.AudioFormats) _audioFormat.Items.Add(f.Label);
        _audioFormat.SelectedIndex = 0;
        var row = new FlowLayoutPanel { AutoSize = true };
        row.Controls.Add(Theme.Lbl("From"));
        row.Controls.Add(_audioSource);
        root.Controls.Add(row);
        var row2 = new FlowLayoutPanel { AutoSize = true };
        row2.Controls.Add(Theme.Lbl("As"));
        row2.Controls.Add(_audioFormat);
        root.Controls.Add(row2);
        root.Controls.Add(Theme.Btn("Extract audio", (_, _) => ExtractAudio(), primary: true));
        return root;
    }

    Control BuildJobsPage()
    {
        var root = new TableLayoutPanel { RowCount = 2, ColumnCount = 1, Padding = new Padding(10) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _jobList.Columns.Add("Job", 170);
        _jobList.Columns.Add("Status", 80);
        _jobList.Columns.Add("%", 50);
        _jobList.Columns.Add("Details", 400);
        _jobList.DoubleClick += (_, _) => { if (SelectedJob()?.OutputPath is string p && File.Exists(p)) OpenFolder(p, select: true); };
        root.Controls.Add(_jobList);
        var b = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        b.Controls.Add(Theme.Btn("Cancel job", (_, _) => { if (SelectedJob() is Job j) _jobs.Cancel(j); }));
        b.Controls.Add(Theme.Btn("Show file", (_, _) => { if (SelectedJob()?.OutputPath is string p && File.Exists(p)) OpenFolder(p, select: true); }));
        b.Controls.Add(Theme.Btn("Clear finished", (_, _) =>
        {
            foreach (ListViewItem it in _jobList.Items.Cast<ListViewItem>().ToList())
                if (it.Tag is Job j && !j.IsActive) _jobList.Items.Remove(it);
        }));
        root.Controls.Add(b);
        return root;
    }

    Job? SelectedJob() => _jobList.SelectedItems.Count > 0 ? _jobList.SelectedItems[0].Tag as Job : null;

    // ------------------------------------------------------------------ startup

    async Task OnLoadAsync()
    {
        RefreshRecent();
        UpdateEngineStatus();
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppPaths.Root, "webview"));
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            Directory.CreateDirectory(AppPaths.CacheDir);
            core.SetVirtualHostNameToFolderMapping("cache.local", AppPaths.CacheDir, CoreWebView2HostResourceAccessKind.Allow);
            core.WebMessageReceived += OnWebMessage;
            // The page is served from the same host as the separated voice/music files, so the
            // live mix can use Web Audio gain (louder than 100%) like the export does.
            var appDir = Path.Combine(AppPaths.CacheDir, "_app");
            Directory.CreateDirectory(appDir);
            using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("player.html")!)
            using (var f = File.Create(Path.Combine(appDir, "player.html"))) s.CopyTo(f);
            core.Navigate("https://cache.local/_app/player.html");
        }
        catch (Exception ex)
        {
            Log.Write("WebView2 failed: " + ex);
            ShowNoPreviewPanel();
        }
        await Task.Yield();   // let the window paint first
        try { WhatsNewForm.ShowIfUpdated(this); } catch (Exception ex) { Log.Write("What's new: " + ex.Message); }
        if (FFmpeg.FindFfmpeg() == null || !Engine.Installed)
        {
            if (MessageBox.Show(this, "Welcome! Video Editor needs two free downloads before it can work:\n\n- FFmpeg (reads and writes video)\n- The AI engine (Whisper for subtitles, Demucs for music, offline translator)\n\nThe setup window lets you pick the drive for these big files, finds your GPU and picks the right version. Open it now?",
                    "First time setup", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                OpenSetup();
        }
        var args = Environment.GetCommandLineArgs();
        if (args.Length > 1 && File.Exists(args[1])) await OpenFileAsync(args[1]);
    }

    void UpdateEngineStatus()
    {
        var ff = FFmpeg.FindFfmpeg() != null;
        var eng = Engine.Installed;
        var s = AppSettings.Current;
        var dev = s.Device == "auto" ? "Auto" : s.Device.ToUpperInvariant();
        _engineStatus.Text = (ff ? "FFmpeg: ready" : "FFmpeg: missing") + "   " +
            (eng ? $"AI engine: ready ({(s.EngineFlavor.Length > 0 ? s.EngineFlavor.ToUpperInvariant() : "dev")})" : "AI engine: missing") + $"   Device: {dev}";
        _engineStatus.ForeColor = ff && eng ? Theme.Muted : Theme.Warn;
    }

    // ------------------------------------------------------------------ player bridge

    void Post(object msg)
    {
        if (!_webReady) return;
        try { _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(msg, AppSettings.Json)); } catch { }
    }

    object CuesForPlayer() => (_project?.Cues ?? new()).Select(c => new
    {
        start = c.Start, end = c.End, text = c.Text,
        words = c.Words.Select(w => new { start = w.Start, end = w.End, text = w.Text }),
        wordsOk = c.WordsMatchText,
    });

    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var m = doc.RootElement;
            switch (m.GetProperty("type").GetString())
            {
                case "ready":
                    _webReady = true;
                    Post(new { type = "style", style = _style });
                    if (_project != null) LoadIntoPlayer();
                    break;
                case "time":
                    _playerTime = m.GetProperty("t").GetDouble();
                    FollowPlayer();
                    break;
                case "error":
                    _ = MakeProxyAndReloadAsync();
                    break;
                case "drop":
                    if (e.AdditionalObjects != null)
                        foreach (var o in e.AdditionalObjects)
                            if (o is CoreWebView2File f) { _ = OpenFileAsync(f.Path); break; }
                    break;
                case "cancelJob":
                    var run = _jobs.Jobs.FirstOrDefault(x => x.Status == "Running");
                    if (run != null && MessageBox.Show(this, $"Stop \"{run.Name}\"?", "Cancel", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        _jobs.Cancel(run);
                    break;
                case "key":
                    var key = m.GetProperty("key").GetString();
                    var ctrl = m.GetProperty("ctrl").GetBoolean();
                    if (ctrl && key == "o") OpenDialog();
                    break;
            }
        }
        catch (Exception ex) { Log.Write("player message: " + ex.Message); }
    }

    void ShowNoPreviewPanel()
    {
        var host = _web.Parent!;
        host.Controls.Remove(_web);
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, ColumnCount = 1, RowCount = 3 };
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        var inner = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Anchor = AnchorStyles.None, BackColor = Theme.Bg };
        inner.Controls.Add(new Label { Text = "Video preview is not available", AutoSize = true, Font = Theme.Title, ForeColor = Theme.Text });
        inner.Controls.Add(new Label { Text = "It needs the free Microsoft Edge WebView2 Runtime. Everything else\n(subtitles, music, audio, export) still works without it.", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(3, 8, 3, 8) });
        var link = new LinkLabel { Text = "Download WebView2 Runtime from Microsoft", AutoSize = true, LinkColor = Theme.Accent };
        link.LinkClicked += (_, _) => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://developer.microsoft.com/microsoft-edge/webview2/") { UseShellExecute = true }); } catch { } };
        inner.Controls.Add(link);
        panel.Controls.Add(inner, 0, 1);
        host.Controls.Add(panel);
    }

    void LoadIntoPlayer()
    {
        if (_project == null || !_webReady || _web.CoreWebView2 == null) return;
        var path = _project.PreviewPath;
        string src;
        if (path.StartsWith(AppPaths.CacheDir, StringComparison.OrdinalIgnoreCase))
            src = "https://cache.local/" + string.Join("/", Path.GetRelativePath(AppPaths.CacheDir, path).Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString));
        else
        {
            _web.CoreWebView2.SetVirtualHostNameToFolderMapping("video.local", Path.GetDirectoryName(path)!, CoreWebView2HostResourceAccessKind.Allow);
            src = "https://video.local/" + Uri.EscapeDataString(Path.GetFileName(path));
        }
        Post(new { type = "load", src, cues = CuesForPlayer(), style = _style });
        SendMix();
    }

    bool _proxyRunning;
    async Task MakeProxyAndReloadAsync()
    {
        if (_project == null || _proxyRunning || _project.PreviewPath != _project.Path) return;
        _proxyRunning = true;
        var pr = _project;
        var proxy = Path.Combine(pr.Cache, "preview.mp4");
        if (!File.Exists(proxy))
        {
            var job = _jobs.Add("Preview copy: " + pr.Name, async (j, p, ct) =>
            {
                var tmp = proxy + ".part.mp4";
                await FFmpeg.MakePreviewProxyAsync(pr.Path, tmp, pr.Info, p, ct);
                File.Move(tmp, proxy, true);
            });
            while (job.IsActive) await Task.Delay(300);
            if (job.Status != "Done") { _proxyRunning = false; return; }
        }
        if (_project == pr) { pr.PreviewPath = proxy; LoadIntoPlayer(); }
        _proxyRunning = false;
    }

    void FollowPlayer()
    {
        if (_project == null || _grid.IsCurrentCellInEditMode || _grid.Focused && MouseButtons != MouseButtons.None) return;
        var idx = _project.Cues.FindIndex(c => _playerTime >= c.Start && _playerTime < c.End);
        if (idx < 0 || idx >= _grid.Rows.Count) return;
        if (_grid.CurrentRow?.Index == idx) return;
        _suppressSeek = true;
        _grid.ClearSelection();
        _grid.Rows[idx].Selected = true;
        _grid.CurrentCell = _grid.Rows[idx].Cells[3];
        if (idx < _grid.FirstDisplayedScrollingRowIndex || idx > _grid.FirstDisplayedScrollingRowIndex + _grid.DisplayedRowCount(false) - 1)
            _grid.FirstDisplayedScrollingRowIndex = Math.Max(0, idx - 2);
        _suppressSeek = false;
    }

    bool _suppressSeek;
    void OnGridSelection()
    {
        if (_project == null || _grid.CurrentRow == null) return;
        var i = _grid.CurrentRow.Index;
        if (i < 0 || i >= _project.Cues.Count) return;
        Post(new { type = "select", index = i, seek = _suppressSeek ? (double?)null : _project.Cues[i].Start });
    }

    // ------------------------------------------------------------------ open

    void OpenDialog()
    {
        using var d = new OpenFileDialog { Filter = "Video and audio|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.m4v;*.wmv;*.flv;*.mts;*.ts;*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg;*.opus|All files|*.*" };
        if (d.ShowDialog(this) == DialogResult.OK) _ = OpenFileAsync(d.FileName);
    }

    async Task OpenFileAsync(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".srt" or ".vtt") { ImportSubtitles(path); return; }
        if (FFmpeg.FindFfmpeg() == null) { OpenSetup(); if (FFmpeg.FindFfmpeg() == null) return; }
        try
        {
            SetStatus("Opening " + Path.GetFileName(path) + " ...");
            var info = await FFmpeg.ProbeAsync(path, CancellationToken.None);
            var pr = new VideoProject(path, info);
            if (pr.LoadSavedCues()) SetStatus("Opened. Your earlier subtitles for this video were restored.", Theme.Good);
            else SetStatus($"Opened {pr.Name}: {info.Width}x{info.Height}, {Fmt.Time(info.Duration)}");
            var proxy = Path.Combine(pr.Cache, "preview.mp4");
            if (!info.BrowserPlayable(path) && File.Exists(proxy)) pr.PreviewPath = proxy;
            _project = pr;
            _undo.Clear(); _redo.Clear();
            Text = $"{pr.Name} - {AppTitle}";
            AppSettings.Current.AddRecent(path);
            RefreshRecent();
            FillGrid();
            UpdateStemUi();
            ShowFx();
            LoadIntoPlayer();
            if (!info.BrowserPlayable(path) && pr.PreviewPath == path) _ = MakeProxyAndReloadAsync();
        }
        catch (Exception ex)
        {
            ErrorDialog.Show(this, "Could not open the file", ex.Message);
        }
    }

    void RefreshRecent()
    {
        _recentMenu.DropDownItems.Clear();
        foreach (var f in AppSettings.Current.RecentFiles.Where(File.Exists))
            _recentMenu.DropDownItems.Add(new ToolStripMenuItem(f, null, (_, _) => _ = OpenFileAsync(f)) { ForeColor = Theme.Text });
        _recentMenu.Enabled = _recentMenu.DropDownItems.Count > 0;
    }

    bool NeedProject()
    {
        if (_project != null) return true;
        MessageBox.Show(this, "Open a video first (File > Open, or drop it on the player).", "Video Editor");
        return false;
    }

    bool NeedEngine()
    {
        if (Engine.Installed && FFmpeg.FindFfmpeg() != null) return true;
        OpenSetup();
        return Engine.Installed && FFmpeg.FindFfmpeg() != null;
    }

    // ------------------------------------------------------------------ subtitles

    void GenerateSubtitles()
    {
        if (!NeedProject() || !NeedEngine()) return;
        var pr = _project!;
        if (pr.Cues.Count > 0 && MessageBox.Show(this, "Replace the current subtitles with new ones?", "Generate subtitles", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        PushUndo();
        var style = _style.Clone();
        _subInfo.Text = "Working... the list is locked until the new subtitles arrive.";
        _grid.ReadOnly = true;
        var job = _jobs.Add("Subtitles: " + pr.Name, (j, p, ct) => Workflows.GenerateSubtitlesAsync(pr, style, p, ct, _jobs.RaiseWarning), j =>
        {
            _grid.ReadOnly = false;
            if (_project != pr) return;
            FillGrid();
            Post(new { type = "cues", cues = CuesForPlayer() });
            SetStatus($"{pr.Cues.Count} subtitles ready. Click a line to jump there, double-click text to edit.", Theme.Good);
        });
        _ = UnlockGridWhenFinishedAsync(job);
        ShowPage("Subtitles");
    }

    bool _loadingLang;

    /// <summary>English speech shows the English models; any other language shows the multilingual ones.</summary>
    void LoadLanguageControls()
    {
        _loadingLang = true;
        var s = AppSettings.Current;
        _speechBox.SelectedItem = _speechBox.Items.Cast<Lang>().FirstOrDefault(l => l.Code == s.SpeechLanguage) ?? _speechBox.Items[1];
        _targetBox.SelectedItem = _targetBox.Items.Cast<Lang>().FirstOrDefault(l => l.Code == s.SubtitleLanguage) ?? _targetBox.Items[0];
        _modelBox.Items.Clear();
        var english = s.SpeechLanguage == "en";
        var models = english ? new[] { "tiny.en", "base.en", "small.en", "medium.en", "large-v3-turbo", "large-v3" } : new[] { "small", "medium", "large-v3-turbo", "large-v3" };
        foreach (var m in models) _modelBox.Items.Add(ModelChoices.Short(m));
        var cur = english ? s.WhisperModel : s.WhisperModelOther;
        var pick = models.Contains(cur) ? cur : english ? "small.en" : "large-v3-turbo";
        _modelBox.SelectedItem = _modelBox.Items.Cast<Choice>().First(c => c.Value == pick);
        _loadingLang = false;
        UpdateLangHint();
    }

    void UpdateLangHint()
    {
        var s = AppSettings.Current;
        var plan = Workflows.PlanLanguages(s);
        var speech = Languages.Name(s.SpeechLanguage);
        var target = s.SubtitleLanguage == Languages.Same ? (s.SpeechLanguage == "auto" ? "the spoken language" : speech) : Languages.Name(s.SubtitleLanguage);
        var how = plan.Translate ? " Whisper writes what it hears, then the offline translator makes the " + target + " version." :
                  plan.Task == "translate" ? " Whisper translates straight to English." : "";
        var warn = s.SpeechLanguage != "en" && plan.Model is "small" ? " For Urdu/Arabic pick large-v3-turbo for good accuracy." : "";
        _langHint.Text = $"Hears {speech}, writes {target}.{how}{warn}";
    }

    async Task UnlockGridWhenFinishedAsync(Job job)
    {
        while (job.IsActive) await Task.Delay(400);
        _grid.ReadOnly = false;
        _grid.Columns[0].ReadOnly = true;
        if (job.Status != "Done") FillGrid();
    }

    void FillGrid()
    {
        _grid.SuspendLayout();
        _grid.Rows.Clear();
        if (_project != null)
            for (int i = 0; i < _project.Cues.Count; i++)
            {
                var c = _project.Cues[i];
                _grid.Rows.Add(i + 1, Fmt.Time(c.Start, true), Fmt.Time(c.End, true), c.Text);
            }
        _grid.ResumeLayout();
        var n = _project?.Cues.Count ?? 0;
        _subInfo.Text = _project == null ? "Open a video, then click Generate subtitles."
            : n == 0 ? "No subtitles yet. Click Generate subtitles (English speech) or File > Import."
            : $"{n} subtitles. Double-click to edit. Times: m:ss.mmm";
    }

    void CuesChanged(bool refill = true)
    {
        if (_project == null) return;
        _project.SaveCues();
        if (refill)
        {
            var first = _grid.FirstDisplayedScrollingRowIndex;
            var cur = _grid.CurrentRow?.Index ?? -1;
            FillGrid();
            if (first >= 0 && first < _grid.Rows.Count) _grid.FirstDisplayedScrollingRowIndex = first;
            if (cur >= 0 && cur < _grid.Rows.Count) { _suppressSeek = true; _grid.CurrentCell = _grid.Rows[cur].Cells[3]; _suppressSeek = false; }
        }
        Post(new { type = "cues", cues = CuesForPlayer() });
    }

    void OnCellEdited(object? sender, DataGridViewCellEventArgs e)
    {
        if (_project == null || e.RowIndex < 0 || e.RowIndex >= _project.Cues.Count) return;
        var c = _project.Cues[e.RowIndex];
        var val = _grid.Rows[e.RowIndex].Cells[e.ColumnIndex].Value?.ToString() ?? "";
        switch (e.ColumnIndex)
        {
            case 1 when Fmt.TryParseTime(val, out var s): c.Start = Math.Max(0, s); break;
            case 2 when Fmt.TryParseTime(val, out var t): c.End = Math.Max(c.Start + 0.05, t); break;
            case 3: c.Text = val.Replace("\r", ""); break;
        }
        _grid.Rows[e.RowIndex].Cells[1].Value = Fmt.Time(c.Start, true);
        _grid.Rows[e.RowIndex].Cells[2].Value = Fmt.Time(c.End, true);
        CuesChanged(refill: false);
    }

    List<int> SelectedRows() => _grid.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Index).Where(i => _project != null && i < _project.Cues.Count).OrderBy(i => i).ToList();

    void AddCue()
    {
        if (!NeedProject()) return;
        PushUndo();
        var t = _playerTime;
        var c = new Cue { Start = t, End = Math.Min(t + 2, Math.Max(t + 0.5, _project!.Info.Duration)), Text = "New subtitle" };
        _project.Cues.Add(c);
        _project.Cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        CuesChanged();
        var i = _project.Cues.IndexOf(c);
        _grid.CurrentCell = _grid.Rows[i].Cells[3];
        _grid.BeginEdit(true);
    }

    void SplitCue()
    {
        var rows = SelectedRows();
        if (_project == null || rows.Count == 0) return;
        PushUndo();
        var i = rows[0];
        var (a, b) = Captioner.Split(_project.Cues[i]);
        _project.Cues[i] = a;
        _project.Cues.Insert(i + 1, b);
        CuesChanged();
    }

    void MergeCues()
    {
        var rows = SelectedRows();
        if (_project == null || rows.Count == 0) return;
        if (rows.Count == 1) { if (rows[0] + 1 >= _project.Cues.Count) return; rows.Add(rows[0] + 1); }
        PushUndo();
        var merged = _project.Cues[rows[0]];
        for (int k = 1; k < rows.Count; k++) merged = Captioner.Merge(merged, _project.Cues[rows[k]]);
        for (int k = rows.Count - 1; k >= 1; k--) _project.Cues.RemoveAt(rows[k]);
        _project.Cues[rows[0]] = merged;
        CuesChanged();
    }

    void DeleteCues()
    {
        var rows = SelectedRows();
        if (_project == null || rows.Count == 0) return;
        PushUndo();
        foreach (var i in rows.OrderByDescending(x => x)) _project.Cues.RemoveAt(i);
        CuesChanged();
    }

    void SetTimeFromPlayer(bool start)
    {
        var rows = SelectedRows();
        if (_project == null || rows.Count == 0) return;
        PushUndo();
        var c = _project.Cues[rows[0]];
        if (start) c.Start = Math.Min(_playerTime, c.End - 0.05); else c.End = Math.Max(_playerTime, c.Start + 0.05);
        CuesChanged();
    }

    void ShiftTimes()
    {
        if (_project == null || _project.Cues.Count == 0) return;
        var s = Prompt("Shift all subtitles by how many seconds?\n(negative = earlier, for example -0.5)", "0.0");
        if (s == null || !double.TryParse(s.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) || d == 0) return;
        PushUndo();
        foreach (var c in _project.Cues)
        {
            c.Start = Math.Max(0, c.Start + d); c.End = Math.Max(c.Start + 0.05, c.End + d);
            foreach (var w in c.Words) { w.Start = Math.Max(0, w.Start + d); w.End = Math.Max(0, w.End + d); }
        }
        CuesChanged();
    }

    void FindReplace()
    {
        if (_project == null || _project.Cues.Count == 0) return;
        var find = Prompt("Find:", "");
        if (string.IsNullOrEmpty(find)) return;
        var repl = Prompt($"Replace \"{find}\" with:", "");
        if (repl == null) return;
        PushUndo();
        int n = 0;
        foreach (var c in _project.Cues)
        {
            var before = c.Text;
            c.Text = System.Text.RegularExpressions.Regex.Replace(c.Text, System.Text.RegularExpressions.Regex.Escape(find), repl.Replace("$", "$$"), System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (before != c.Text) n++;
        }
        CuesChanged();
        SetStatus($"Replaced in {n} subtitles.");
    }

    void PushUndo()
    {
        if (_project == null) return;
        _undo.Push(JsonSerializer.Serialize(_project.Cues, AppSettings.Json));
        if (_undo.Count > 200) { var keep = _undo.Take(150).Reverse().ToList(); _undo.Clear(); foreach (var k in keep) _undo.Push(k); }
        _redo.Clear();
    }

    void Undo()
    {
        if (_grid.IsCurrentCellInEditMode || _project == null || _undo.Count == 0) return;
        _redo.Push(JsonSerializer.Serialize(_project.Cues, AppSettings.Json));
        _project.Cues = JsonSerializer.Deserialize<List<Cue>>(_undo.Pop(), AppSettings.Json)!;
        CuesChanged();
    }

    void Redo()
    {
        if (_grid.IsCurrentCellInEditMode || _project == null || _redo.Count == 0) return;
        _undo.Push(JsonSerializer.Serialize(_project.Cues, AppSettings.Json));
        _project.Cues = JsonSerializer.Deserialize<List<Cue>>(_redo.Pop(), AppSettings.Json)!;
        CuesChanged();
    }

    void ImportSubtitles(string? path = null)
    {
        if (!NeedProject()) return;
        if (path == null)
        {
            using var d = new OpenFileDialog { Filter = "Subtitles|*.srt;*.vtt" };
            if (d.ShowDialog(this) != DialogResult.OK) return;
            path = d.FileName;
        }
        PushUndo();
        _project!.Cues = SubtitleIO.Parse(File.ReadAllText(path));
        _project.Segments = new();
        CuesChanged();
        SetStatus($"Imported {_project.Cues.Count} subtitles.");
    }

    void SaveSubtitles(string kind)
    {
        if (_project == null || _project.Cues.Count == 0) { MessageBox.Show(this, "There are no subtitles to save yet.", "Video Editor"); return; }
        using var d = new SaveFileDialog
        {
            FileName = Path.GetFileNameWithoutExtension(_project.Path) + "." + kind,
            InitialDirectory = AppPaths.OutputDirFor(_project.Path),
            Filter = kind switch { "vtt" => "WebVTT|*.vtt", "ass" => "Advanced SubStation|*.ass", "txt" => "Text|*.txt", _ => "SubRip|*.srt" },
        };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        var text = kind switch
        {
            "vtt" => SubtitleIO.ToVtt(_project.Cues),
            "ass" => SubtitleIO.ToAss(_project.Cues, _style, Math.Max(1, _project.Info.Width), Math.Max(1, _project.Info.Height)),
            "txt" => SubtitleIO.ToTxt(_project.Cues),
            _ => SubtitleIO.ToSrt(_project.Cues),
        };
        File.WriteAllText(d.FileName, text, new System.Text.UTF8Encoding(kind != "srt"));
        SetStatus("Saved " + Path.GetFileName(d.FileName), Theme.Good);
    }

    // ------------------------------------------------------------------ style

    void SelectStyleInBox()
    {
        var idx = -1;
        for (int i = 0; i < _styleBox.Items.Count; i++) if (((SubtitleStyle)_styleBox.Items[i]!).Name == _style.Name) idx = i;
        _styleBox.SelectedIndex = idx >= 0 ? idx : _styleBox.Items.Count - 1;
    }

    void EditStyle()
    {
        var before = _style.Clone();
        using var f = new StyleForm(_style.Clone());
        f.StyleEdited += s => { _style = s.Clone(); Post(new { type = "style", style = _style }); };
        if (f.ShowDialog(this) != DialogResult.OK)
        {
            _style = before;
            Post(new { type = "style", style = _style });
            return;
        }
        _style = f.Result.Clone();
        _style.Name = "Custom";
        SelectStyleInBox();
        _reel.Checked = _style.ReelMode;
        OnStyleChanged(before.ReelMode != _style.ReelMode);
    }

    void OnStyleChanged(bool recut)
    {
        AppSettings.Current.Style = _style.Clone();
        AppSettings.Current.Save();
        if (recut && _project != null && _project.Segments.Count > 0)
        {
            if (_project.Cues.Count > 0 && _undo.Count > 0 &&
                MessageBox.Show(this, "Re-cut the subtitles for this caption mode? Manual edits to the text will be replaced.", "Caption mode", MessageBoxButtons.YesNo) != DialogResult.Yes)
            { Post(new { type = "style", style = _style }); return; }
            PushUndo();
            _project.RebuildCues(_style);
            CuesChanged();
        }
        Post(new { type = "style", style = _style });
    }

    // ------------------------------------------------------------------ music & audio

    void UpdateStemUi()
    {
        var has = _project?.HasStems == true;
        if (!has) _livePreview.Checked = false;
        if (!_fxLoading) OnFxChanged();
        _stemInfo.Text = _project == null ? "Open a video first."
            : has ? "Voice and music are separated. Move the sliders; tick the box below to hear it in the player."
            : "Step 1: separate the voice and the music (AI, runs once per video and is saved).";
        SendMix();
    }

    void SeparateStems()
    {
        if (!NeedProject() || !NeedEngine()) return;
        var pr = _project!;
        _jobs.Add("Voice/music split: " + pr.Name, (j, p, ct) => Workflows.EnsureStemsAsync(pr, p, ct, _jobs.RaiseWarning), j =>
        {
            if (_project != pr) return;
            UpdateStemUi();
            _livePreview.Checked = true;
            SetStatus("Voice and music separated. Use the sliders to set the music level.", Theme.Good);
        });
    }

    void SetLevels(int voice, int music) { _voiceBar.Value = voice; _musicBar.Value = music; }

    void OnLevelsChanged()
    {
        _voiceVal.Text = _voiceBar.Value + "%";
        _musicVal.Text = _musicBar.Value == 0 ? "off" : _musicBar.Value + "%";
        if (_project != null) { _project.VoiceLevel = _voiceBar.Value / 100.0; _project.MusicLevel = _musicBar.Value / 100.0; }
        SendMix();
    }

    void SendMix()
    {
        if (_project == null) return;
        static string Url(string p) => CacheUrl(p);
        var on = _livePreview.Checked && _project.HasStems;
        Post(new
        {
            type = "mix", on,
            voiceSrc = on ? Url(_project.VocalsPath) : "",
            musicSrc = on ? Url(_project.MusicPath) : "",
            voice = _voiceBar.Value / 100.0, music = _musicBar.Value / 100.0,
        });
    }

    VoiceEffect CurrentFx()
    {
        var preset = (_fxPreset.SelectedItem as Choice)?.Value ?? "none";
        var ai = (_fxAi.SelectedItem as Choice)?.Value ?? "";
        var reference = ai == "custom" ? _project?.Fx.AiReference ?? "" : "";
        if (ai == "custom" && reference.Length == 0) ai = "";
        var mood = (_fxMood.SelectedItem as Choice)?.Value ?? "none";
        return new VoiceEffect(preset, preset == "custom" ? _fxPitch.Value : 0, _fxEnhance.Checked, ai, reference, mood);
    }

    void OnFxChanged()
    {
        var preset = (_fxPreset.SelectedItem as Choice)?.Value ?? "none";
        if (_fxPitchRow != null) _fxPitchRow.Visible = preset == "custom";
        _fxPitchVal.Text = _fxPitch.Value == 0 ? "0" : $"{_fxPitch.Value:+0;-0} semitones";
        if (_fxLoading) return;
        var fx = CurrentFx();
        if (_project != null) _project.Fx = fx;
        var note = VoiceFx.Presets.FirstOrDefault(p => p.Id == preset)?.Note ?? "";
        var lines = new List<string>();
        if (!fx.Active) lines.Add("No voice effect.");
        else
        {
            lines.Add("Effect: " + fx.Describe() + (note.Length > 0 && preset != "none" ? ". " + note : "."));
            if (fx.HasAi)
                lines.Add("The AI voice needs the voice and music separated first and the AI voice model (about 125 MB, once). It takes about as long as the video on a normal CPU, then it is saved. Every speaker in the video gets the new voice. It sounds best with one speaker and clear speech.");
            else if (preset != "none")
                lines.Add("Filters change the pitch and tone of the same voice. For a really different person, use an AI voice.");
            if (fx.Mood != "none")
                lines.Add("Mood changes the tone, energy and shake of the voice. It cannot change how the words were spoken, so it works best when the speaker already sounds a little like that.");
            if (_project?.HasStems != true && fx.HasFilters && !fx.HasAi)
                lines.Add("The voice and music are not separated, so the filter goes on all the sound (music too).");
        }
        _fxInfo.Text = string.Join(Environment.NewLine, lines);
    }

    void OnAiVoicePicked()
    {
        var id = (_fxAi.SelectedItem as Choice)?.Value ?? "";
        if (id == "custom")
        {
            using var dlg = new OpenFileDialog
            {
                Title = "Pick a recording of the voice you want (10 to 60 seconds of clear speech, no music)",
                Filter = "Audio or video|*.wav;*.mp3;*.m4a;*.aac;*.flac;*.ogg;*.opus;*.wma;*.mp4;*.mkv;*.mov;*.webm|All files|*.*",
            };
            var ok = MessageBox.Show(this,
                "Pick a recording of the voice you want: 10 to 60 seconds of clear speech by one person, without music.\n\n" +
                "Only use a voice you have the right to use: your own, or a person who gave you permission. Copying someone's voice to fool people can be against the law.",
                "Copy a voice", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) == DialogResult.OK;
            if (!ok || dlg.ShowDialog(this) != DialogResult.OK || _project == null)
            {
                _fxLoading = true;
                SelectChoice(_fxAi, _project?.Fx.AiVoice ?? "");
                _fxLoading = false;
                OnFxChanged();
                return;
            }
            _project.Fx = _project.Fx with { AiVoice = "custom", AiReference = dlg.FileName };
        }
        OnFxChanged();
    }

    static void SelectChoice(ComboBox box, string value)
    {
        for (int i = 0; i < box.Items.Count; i++)
            if (box.Items[i] is Choice c && c.Value == value) { box.SelectedIndex = i; return; }
        box.SelectedIndex = 0;
    }

    /// <summary>Puts the project's saved effect back into the controls (when a video is opened).</summary>
    void ShowFx()
    {
        var fx = _project?.Fx ?? new VoiceEffect();
        _fxLoading = true;
        _fxEnhance.Checked = fx.Enhance;
        SelectChoice(_fxPreset, fx.Preset);
        SelectChoice(_fxMood, fx.Mood);
        _fxPitch.Value = Math.Clamp(fx.Semitones, -12, 12);
        SelectChoice(_fxAi, fx.AiVoice);
        _fxLoading = false;
        OnFxChanged();
    }

    void PreviewVoiceFx()
    {
        if (!NeedProject()) return;
        var pr = _project!;
        if (!pr.Info.HasAudio) { MessageBox.Show(this, "This file has no sound.", "Video Editor"); return; }
        pr.Fx = CurrentFx();
        if ((pr.Fx.HasAi || pr.HasStems) && !NeedEngine()) return;
        var from = _playerTime;
        var fx = pr.Fx;
        _jobs.Add("Voice preview: " + pr.Name, async (j, p, ct) => j.OutputPath = await Workflows.PreviewAudioAsync(pr, from, 12, p, ct, _jobs.RaiseWarning), j =>
        {
            if (_project != pr || j.OutputPath == null || !File.Exists(j.OutputPath)) return;
            _livePreview.Checked = false;
            Post(new { type = "previewAudio", src = CacheUrl(j.OutputPath), t = from });
            SetStatus("Playing 12 s with: " + (fx.Active ? fx.Describe() : "no effect") + ". Press pause to stop.", Theme.Good);
        });
    }

    static string CacheUrl(string p) => "https://cache.local/" + string.Join("/", Path.GetRelativePath(AppPaths.CacheDir, p).Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString));

    void ExtractAudio()
    {
        if (!NeedProject()) return;
        var pr = _project!;
        if (!pr.Info.HasAudio) { MessageBox.Show(this, "This file has no sound.", "Video Editor"); return; }
        var source = _audioSource.SelectedIndex switch { 1 => "voice", 2 => "music", 3 => "mix", _ => "original" };
        pr.Fx = CurrentFx();
        if ((source != "original" || pr.Fx.HasAi || (pr.Fx.HasFilters && pr.HasStems)) && !NeedEngine()) return;
        var fmt = FFmpeg.AudioFormats[_audioFormat.SelectedIndex].Key;
        _jobs.Add($"Audio ({source}): " + pr.Name, async (j, p, ct) => j.OutputPath = await Workflows.ExportAudioAsync(pr, fmt, source, p, ct, _jobs.RaiseWarning), Finished);
    }

    // ------------------------------------------------------------------ export

    void ExportVideoDialog(bool burn = false, bool music = false)
    {
        if (!NeedProject()) return;
        var pr = _project!;
        pr.Fx = CurrentFx();
        using var f = new ExportForm(pr.Cues.Count > 0, pr.HasStems, burn || (pr.Cues.Count > 0 && !music), music || (pr.HasStems && _musicBar.Value != 100), pr.Fx.Active ? pr.Fx.Describe() : null);
        if (f.ShowDialog(this) != DialogResult.OK) return;
        var fx = f.UseVoiceFx ? pr.Fx : new VoiceEffect();
        if ((f.ChangeMusic || fx.HasAi || (fx.HasFilters && pr.HasStems)) && !NeedEngine()) return;
        var opt = new Workflows.VideoExport(f.Burn, f.ChangeMusic, f.SoftSubs, _style.Clone());
        var snapshot = new VideoProject(pr.Path, pr.Info) { Cues = pr.Cues.Select(c => c.Clone()).ToList(), VoiceLevel = pr.VoiceLevel, MusicLevel = pr.MusicLevel, Fx = fx };
        _jobs.Add("Export video: " + pr.Name, async (j, p, ct) => j.OutputPath = await Workflows.ExportVideoAsync(snapshot, opt, p, ct, _jobs.RaiseWarning), Finished);
    }

    void Finished(Job j)
    {
        UpdateStemUi();
        if (j.OutputPath == null) return;
        SetStatus("Saved " + j.OutputPath, Theme.Good);
        if (AppSettings.Current.OpenFolderWhenDone) OpenFolder(j.OutputPath, select: true);
    }

    // ------------------------------------------------------------------ jobs view

    void OnJobChanged(Job j)
    {
        var item = _jobList.Items.Cast<ListViewItem>().FirstOrDefault(i => i.Tag == j);
        if (item == null)
        {
            item = new ListViewItem(new[] { j.Name, "", "", "" }) { Tag = j };
            _jobList.Items.Insert(0, item);
        }
        item.SubItems[1].Text = j.Status;
        item.SubItems[2].Text = j.Status == "Running" ? $"{j.Percent:0}" : j.Status == "Done" ? "100" : "";
        item.SubItems[3].Text = j.Message;
        item.ForeColor = j.Status switch { "Failed" => Theme.Bad, "Done" => Theme.Good, "Cancelled" => Theme.Muted, _ => Theme.Text };

        var running = _jobs.Jobs.FirstOrDefault(x => x.Status == "Running");
        var waiting = _jobs.Jobs.Count(x => x.Status == "Waiting");
        if (running != null)
        {
            var pct = Math.Clamp(running.Percent, 0, 100);
            _statusBar.Visible = true;
            _statusBar.Value = (int)pct;
            _statusPct.Visible = true;
            _statusPct.Text = $"{pct:0}%";
            SetStatus($"{running.Name}: {running.Message}" + (waiting > 0 ? $"   (+{waiting} waiting)" : ""));
            Post(new { type = "busy", show = true, title = running.Name, pct, msg = running.Message, waiting,
                elapsed = running.Started.HasValue ? (DateTime.Now - running.Started.Value).TotalSeconds : 0 });
            Taskbar.SetProgress(Handle, pct);
            if (_generateBtn != null) _generateBtn.Text = running.Name.StartsWith("Subtitles") ? $"Working... {pct:0}%" : "Generate subtitles";
            if (_separateBtn != null) _separateBtn.Text = running.Name.StartsWith("Voice/music") ? $"Separating... {pct:0}%" : "Separate voice and music";
        }
        else
        {
            _statusBar.Visible = false;
            _statusPct.Visible = false;
            Post(new { type = "busy", show = false });
            Taskbar.Clear(Handle);
            if (_generateBtn != null) _generateBtn.Text = "Generate subtitles";
            if (_separateBtn != null) _separateBtn.Text = "Separate voice and music";
            if (j.Status == "Failed") SetStatus($"{j.Name} failed: {j.Message}", Theme.Bad);
            else if (j.Status == "Done" && j.OutputPath == null) SetStatus($"{j.Name}: done", Theme.Good);
        }
        _tabButtons["Jobs"].Text = running != null || waiting > 0 ? $"Jobs ({(running != null ? 1 : 0) + waiting})" : "Jobs";
    }

    // ------------------------------------------------------------------ misc

    void RestoreWindow()
    {
        var b = AppSettings.Current.WindowBounds;
        if (b.Length == 4)
        {
            var r = new Rectangle(b[0], b[1], Math.Max(b[2], MinimumSize.Width), Math.Max(b[3], MinimumSize.Height));
            // only if it is still on a connected screen
            if (Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(r)))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = r;
            }
        }
        if (AppSettings.Current.WindowMaximized) WindowState = FormWindowState.Maximized;
    }

    void OpenSettings()
    {
        using var f = new SettingsForm();
        if (f.ShowDialog(this) == DialogResult.OK)
        {
            LoadLanguageControls();
            _cleanVoice.Checked = AppSettings.Current.CleanVoiceBeforeSubtitles;
        }
        UpdateEngineStatus();
    }

    void OpenSetup()
    {
        using var f = new SetupForm();
        f.ShowDialog(this);
        UpdateEngineStatus();
    }

    void OpenModels()
    {
        using var f = new ModelsForm();
        f.ShowDialog(this);
    }

    void ClearCache()
    {
        if (MessageBox.Show(this, "Delete saved voice/music separations, preview copies and autosaved subtitles of ALL videos?", "Clear cache", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        try
        {
            foreach (var d in Directory.GetDirectories(AppPaths.CacheDir))
                if (_project == null || !_project.Cache.Equals(d, StringComparison.OrdinalIgnoreCase)) Directory.Delete(d, true);
            SetStatus("Cache cleared (the open video's cache was kept).");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Clear cache"); }
    }

    void SetStatus(string text, Color? color = null)
    {
        _status.Text = text.Replace("\n", " ");
        _status.ForeColor = color ?? Theme.Text;
    }

    void BeginInvokeSafe(Action a)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(a); } catch { }
    }

    public static void OpenFolder(string path, bool select = false)
    {
        try
        {
            if (select) System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
            else { Directory.CreateDirectory(path); System.Diagnostics.Process.Start("explorer.exe", $"\"{path}\""); }
        }
        catch { }
    }

    string? Prompt(string question, string value)
    {
        using var f = new Form { Text = "Video Editor", Size = new Size(420, 170), FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false };
        var l = new Label { Text = question, Left = 12, Top = 10, Width = 380, Height = 40 };
        var t = new TextBox { Text = value, Left = 12, Top = 54, Width = 380 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 236, Top = 88, Width = 75 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 317, Top = 88, Width = 75 };
        f.Controls.AddRange(new Control[] { l, t, ok, cancel });
        f.AcceptButton = ok; f.CancelButton = cancel;
        Theme.Apply(f);
        return f.ShowDialog(this) == DialogResult.OK ? t.Text : null;
    }

    static readonly Keys[] EditorKeys =
    {
        Keys.Control | Keys.Delete, Keys.Control | Keys.K, Keys.Control | Keys.M, Keys.Control | Keys.Z, Keys.Control | Keys.Y,
        Keys.Control | Keys.N, Keys.Control | Keys.OemOpenBrackets, Keys.Control | Keys.OemCloseBrackets, Keys.Control | Keys.H,
        Keys.Control | Keys.T, Keys.Control | Keys.S, Keys.Control | Keys.I,
    };

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // while a subtitle is being typed, keys like Ctrl+Delete / Ctrl+Z belong to the text box, not the menu
        if (_grid.IsCurrentCellInEditMode && EditorKeys.Contains(keyData)) return false;
        // Space toggles playback when the grid is not being edited
        if (keyData == Keys.Space && !_grid.IsCurrentCellInEditMode && ActiveControl is not TextBoxBase && ActiveControl is not ComboBox)
        {
            Post(new { type = "toggle" });
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
