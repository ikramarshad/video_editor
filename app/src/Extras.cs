using System.Runtime.InteropServices;

namespace VideoEditor;

/// <summary>Green progress on the app's taskbar button (Windows 7+), so progress shows even when minimised.</summary>
public static class Taskbar
{
    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, int state);
    }

    [ComImport, Guid("56fdf344-fd6d-11d0-958a-006097c9a090"), ClassInterface(ClassInterfaceType.None)]
    class TaskbarInstance { }

    static ITaskbarList3? _tb;
    static bool _failed;

    static ITaskbarList3? Get()
    {
        if (_tb != null || _failed) return _tb;
        try { _tb = (ITaskbarList3)new TaskbarInstance(); _tb.HrInit(); }
        catch { _failed = true; }
        return _tb;
    }

    public static void SetProgress(IntPtr hwnd, double pct)
    {
        try
        {
            var tb = Get();
            if (tb == null) return;
            if (pct < 0.5) tb.SetProgressState(hwnd, 0x1); // indeterminate
            else { tb.SetProgressState(hwnd, 0x2); tb.SetProgressValue(hwnd, (ulong)(pct * 10), 1000); }
        }
        catch { }
    }

    public static void Clear(IntPtr hwnd)
    {
        try { Get()?.SetProgressState(hwnd, 0); } catch { }
    }
}

/// <summary>A clear error message with the technical details folded away, plus "Copy details" and "Open log".</summary>
public static class ErrorDialog
{
    public static void Show(IWin32Window? owner, string title, string message)
    {
        var lines = message.Trim().Split('\n');
        var first = Friendly(message.Trim());
        using var f = new Form
        {
            Text = title, Size = new Size(560, 250), FormBorderStyle = FormBorderStyle.Sizable, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, MinimumSize = new Size(420, 220),
        };
        var head = new Label { Text = first, Dock = DockStyle.Top, Height = 70, Padding = new Padding(14, 14, 14, 0), Font = Theme.Bold };
        var details = new TextBox { Text = message.Replace("\n", Environment.NewLine), Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill, Visible = false, Font = new Font("Consolas", 8.5f), WordWrap = false };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        var ok = Theme.Btn("OK", (_, _) => f.Close(), primary: true, width: 80);
        buttons.Controls.Add(ok);
        buttons.Controls.Add(Theme.Btn("Open log", (_, _) => MainForm.OpenFolder(AppPaths.LogDir)));
        buttons.Controls.Add(Theme.Btn("Copy details", (_, _) => { try { Clipboard.SetText($"{title}\r\n{message}"); } catch { } }));
        buttons.Controls.Add(Theme.Btn("Show details", (_, _) => { details.Visible = !details.Visible; if (details.Visible && f.Height < 420) f.Height = 420; }));
        f.Controls.Add(details);
        f.Controls.Add(head);
        f.Controls.Add(buttons);
        f.AcceptButton = ok;
        Theme.Apply(f);
        f.ShowDialog(owner);
    }

    /// <summary>Plain words for the errors people hit most. The technical text stays under "Show details".</summary>
    public static string Friendly(string msg)
    {
        var m = msg.ToLowerInvariant();
        if (m.Contains("out of memory") || m.Contains("not enough memory") || m.Contains("bad_alloc"))
            return "The GPU or the computer ran out of memory. Pick a smaller model in Settings, or choose CPU.";
        if (m.Contains("not downloaded yet"))
            return msg;
        if (m.Contains("cannot load the vocabulary") || m.Contains("unable to open file 'model.bin'") || m.Contains("incomplete"))
            return "A model download did not finish. Open Tools > AI models and download it again.";
        if (m.Contains("could not download the model") || m.Contains("connection") || m.Contains("resolve host") || m.Contains("name or service not known")
            || m.Contains("ssl") || m.Contains("timed out") || m.Contains("network"))
            return "Something could not be downloaded. Check the internet connection and try again. (Downloaded models work without internet.)";
        if (m.Contains("no space") || m.Contains("disk full") || m.Contains("not enough space") || m.Contains("not enough free space"))
            return msg.Contains("free") && msg.Length < 220 ? msg : "The disk is full. Free some space, or move the engine and models to another drive in Settings.";
        if (m.Contains("permission denied") || m.Contains("access is denied") || m.Contains("access to the path"))
            return "Windows blocked access to a file. Close other programs using it, or choose another folder.";
        if (m.Contains("matches no streams") || m.Contains("does not contain any stream") || m.Contains("no audio"))
            return "This video has no sound track, so there is nothing to listen to.";
        if (m.Contains("invalid data found") || m.Contains("moov atom not found"))
            return "This file could not be read. It may be damaged or still downloading.";
        if (m.Contains("install") && m.Contains("failed"))
            return "The installation did not finish. Check the internet connection and the free space, then try again.";
        if (m.Contains("stopped unexpectedly"))
            return "The AI engine stopped unexpectedly. Try again; if it keeps happening, choose CPU in Settings or reinstall the engine.";
        if (m.Contains("object reference") || m.Contains("exception") || m.Contains("traceback") || m.Contains("error:") || msg.Length > 200)
            return "Something went wrong. Click 'Show details' to see the technical message (it is also in the log).";
        return msg;
    }
}
