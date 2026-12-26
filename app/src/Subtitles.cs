using System.Drawing;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VideoEditor;

public sealed class Word
{
    public double Start { get; set; }
    public double End { get; set; }
    public string Text { get; set; } = "";
}

public sealed class Cue
{
    public double Start { get; set; }
    public double End { get; set; }
    public string Text { get; set; } = "";
    public List<Word> Words { get; set; } = new();

    public Cue Clone() => new()
    {
        Start = Start, End = End, Text = Text,
        Words = Words.Select(w => new Word { Start = w.Start, End = w.End, Text = w.Text }).ToList()
    };

    /// <summary>Words are kept only while the text still matches them (so karaoke stays right after edits).</summary>
    [JsonIgnore]
    public bool WordsMatchText => Words.Count > 0 &&
        Normalize(string.Concat(Words.Select(w => w.Text))) == Normalize(Text);

    static string Normalize(string s) => Regex.Replace(s, @"\s+", "").ToLowerInvariant();
}

public sealed class SubtitleStyle
{
    public string Name { get; set; } = "Custom";
    public string Font { get; set; } = "Arial";
    /// <summary>Font size in percent of the video height.</summary>
    public double SizePercent { get; set; } = 5;
    public bool Bold { get; set; } = true;
    public bool Uppercase { get; set; } = false;
    public string TextColor { get; set; } = "#FFFFFF";
    public string HighlightColor { get; set; } = "#FDE047";
    public string OutlineColor { get; set; } = "#000000";
    public double OutlinePercent { get; set; } = 0.35;   // of video height
    public double ShadowPercent { get; set; } = 0.15;
    public bool Box { get; set; } = false;
    public string BoxColor { get; set; } = "#000000";
    public int BoxOpacity { get; set; } = 70;             // percent
    public string Position { get; set; } = "bottom";      // bottom | middle | top
    public double MarginPercent { get; set; } = 8;        // from the edge
    public bool WordHighlight { get; set; } = false;      // karaoke style
    public bool ReelMode { get; set; } = false;           // short captions of a few words
    /// <summary>Used automatically for Urdu, Arabic, Persian text (Segoe UI shapes Arabic script on every Windows).</summary>
    public string ArabicScriptFont { get; set; } = "Segoe UI";

    /// <summary>About how many characters fit on one line of this video at this size.</summary>
    public int CharsThatFit(int width, int height)
    {
        if (width <= 0 || height <= 0) return 40;
        var px = height * SizePercent / 100.0;
        var perChar = px * (Uppercase ? 0.62 : 0.52) * (Bold ? 1.06 : 1.0);
        return Math.Max(8, (int)(width * 0.86 / perChar));
    }

    public SubtitleStyle Clone() => (SubtitleStyle)MemberwiseClone();
    public override string ToString() => Name;

    public static List<SubtitleStyle> Presets() => new()
    {
        new() { Name = "Classic", Font = "Arial", SizePercent = 4.2, Bold = false, OutlinePercent = 0.25, ShadowPercent = 0.1, Position = "bottom", MarginPercent = 6 },
        new() { Name = "Reel bold", Font = "Arial Black", SizePercent = 5.2, Bold = true, Uppercase = true, OutlinePercent = 0.45, ShadowPercent = 0.2, Position = "middle", MarginPercent = 30, WordHighlight = true, ReelMode = true },
        new() { Name = "Boxed", Font = "Segoe UI", SizePercent = 4.2, Bold = true, Box = true, BoxOpacity = 70, OutlinePercent = 0.6, ShadowPercent = 0, Position = "bottom", MarginPercent = 10 },
        new() { Name = "Yellow karaoke", Font = "Impact", SizePercent = 6, Bold = false, Uppercase = true, TextColor = "#FFFFFF", HighlightColor = "#FACC15", OutlinePercent = 0.5, Position = "middle", MarginPercent = 25, WordHighlight = true, ReelMode = true },
        new() { Name = "Minimal top", Font = "Segoe UI", SizePercent = 3.6, Bold = false, OutlinePercent = 0.15, ShadowPercent = 0.25, Position = "top", MarginPercent = 6 },
    };
}

public static class SubtitleIO
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static string SrtTime(double s)
    {
        var t = TimeSpan.FromMilliseconds(Math.Round(Math.Max(0, s) * 1000));
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
    }

    static string VttTime(double s) => SrtTime(s).Replace(',', '.');

    static string AssTime(double s)
    {
        var cs = (long)Math.Round(Math.Max(0, s) * 100);
        return $"{cs / 360000}:{cs / 6000 % 60:00}:{cs / 100 % 60:00}.{cs % 100:00}";
    }

    public static string ToSrt(IList<Cue> cues)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < cues.Count; i++)
        {
            sb.Append(i + 1).Append("\r\n");
            sb.Append(SrtTime(cues[i].Start)).Append(" --> ").Append(SrtTime(cues[i].End)).Append("\r\n");
            sb.Append(cues[i].Text.Replace("\r", "").Trim().Replace("\n", "\r\n")).Append("\r\n\r\n");
        }
        return sb.ToString();
    }

    public static string ToVtt(IList<Cue> cues)
    {
        var sb = new StringBuilder("WEBVTT\n\n");
        foreach (var c in cues)
            sb.Append(VttTime(c.Start)).Append(" --> ").Append(VttTime(c.End)).Append('\n')
              .Append(c.Text.Replace("\r", "").Trim()).Append("\n\n");
        return sb.ToString();
    }

    public static string ToTxt(IList<Cue> cues) =>
        string.Join(Environment.NewLine, cues.Select(c => c.Text.Replace("\n", " ").Trim()));

    static readonly Regex TimeLine = new(@"(\d+:)?(\d{1,2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d+:)?(\d{1,2}):(\d{2})[,.](\d{1,3})");

    /// <summary>Reads .srt or .vtt.</summary>
    public static List<Cue> Parse(string text)
    {
        var cues = new List<Cue>();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        Cue? cur = null;
        var buf = new List<string>();
        void Flush()
        {
            if (cur != null) { cur.Text = string.Join("\n", buf).Trim(); if (cur.Text.Length > 0) cues.Add(cur); }
            cur = null; buf.Clear();
        }
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            var m = TimeLine.Match(line);
            if (m.Success)
            {
                Flush();
                double T(int g) => (m.Groups[g].Success && m.Groups[g].Value.Length > 0 ? int.Parse(m.Groups[g].Value.TrimEnd(':'), Inv) * 3600 : 0)
                    + int.Parse(m.Groups[g + 1].Value, Inv) * 60 + int.Parse(m.Groups[g + 2].Value, Inv)
                    + int.Parse(m.Groups[g + 3].Value.PadRight(3, '0'), Inv) / 1000.0;
                cur = new Cue { Start = T(1), End = T(5) };
            }
            else if (line.Length == 0) Flush();
            else if (cur != null) buf.Add(Regex.Replace(line, "<[^>]+>", ""));
        }
        Flush();
        return cues;
    }

    static string AssColor(string hex, int alphaPercentTransparent = 0)
    {
        var c = ColorTranslator.FromHtml(hex);
        var a = (int)Math.Round(255 * alphaPercentTransparent / 100.0);
        return $"&H{a:X2}{c.B:X2}{c.G:X2}{c.R:X2}";
    }

    /// <summary>Advanced SubStation file with the chosen style, sized for this exact video.</summary>
    public static string ToAss(IList<Cue> cues, SubtitleStyle st, int width, int height)
    {
        var size = Math.Max(8, height * st.SizePercent / 100.0);
        var outline = height * st.OutlinePercent / 100.0;
        var shadow = height * st.ShadowPercent / 100.0;
        int align = st.Position switch { "top" => 8, "middle" => 5, _ => 2 };
        var margin = (int)(height * st.MarginPercent / 100.0);
        if (st.Position == "middle")
            margin = 0;
        var sideMargin = (int)(width * 0.06);
        // In ASS the karaoke colour fills from Secondary to Primary: primary = highlight, secondary = normal.
        var primary = st.WordHighlight ? AssColor(st.HighlightColor) : AssColor(st.TextColor);
        var secondary = AssColor(st.TextColor);
        var back = st.Box ? AssColor(st.BoxColor, 100 - st.BoxOpacity) : AssColor("#000000", 40);
        var outlineCol = st.Box ? back : AssColor(st.OutlineColor);
        var sb = new StringBuilder();
        sb.Append("[Script Info]\nScriptType: v4.00+\nWrapStyle: 0\nScaledBorderAndShadow: yes\n");
        sb.Append($"PlayResX: {width}\nPlayResY: {height}\nYCbCr Matrix: TV.709\n\n");
        sb.Append("[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n");
        sb.Append(string.Format(Inv, "Style: Default,{0},{1:0.#},{2},{3},{4},{5},{6},0,0,0,100,100,0,0,{7},{8:0.##},{9:0.##},{10},{11},{11},{12},-1\n\n",
            st.Font, size, primary, secondary, outlineCol, back, st.Bold ? -1 : 0, st.Box ? 3 : 1,
            st.Box ? Math.Max(outline, size * 0.18) : outline, st.Box ? 0 : shadow, align, sideMargin, margin));
        sb.Append("[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n");
        foreach (var c in cues)
        {
            var text = st.WordHighlight && c.WordsMatchText ? Karaoke(c, st) : Escape(Case(c.Text, st));
            if (HasArabicScript(c.Text) && !string.IsNullOrWhiteSpace(st.ArabicScriptFont))
                text = $"{{\\fn{st.ArabicScriptFont}}}" + text;
            sb.Append($"Dialogue: 0,{AssTime(c.Start)},{AssTime(c.End)},Default,,0,0,0,,{text}\n");
        }
        return sb.ToString();
    }

    public static bool HasArabicScript(string s) => s.Any(ch => ch >= '\u0600' && ch <= '\u06FF' || ch >= '\u0750' && ch <= '\u077F' || ch >= '\uFB50' && ch <= '\uFEFF');

    static string Case(string s, SubtitleStyle st) => st.Uppercase ? s.ToUpperInvariant() : s;

    // libass has no escape for a backslash, so a look-alike character is shown instead
    static string Escape(string s) => s.Replace("\\", "\u29F5").Replace("{", "\\{").Replace("}", "\\}")
        .Replace("\r", "").Replace("\n", "\\N");

    static string Karaoke(Cue c, SubtitleStyle st)
    {
        // \k: each word switches to the highlight colour when it is spoken.
        var sb = new StringBuilder();
        double t = c.Start;
        foreach (var w in c.Words)
        {
            var gap = (int)Math.Round((w.Start - t) * 100);
            if (gap > 0) sb.Append($"{{\\k{gap}}}");
            var dur = Math.Max(1, (int)Math.Round((w.End - Math.Max(w.Start, t)) * 100));
            sb.Append($"{{\\k{dur}}}").Append(Escape(Case(w.Text, st)));
            t = Math.Max(t, w.End);
        }
        return sb.ToString();
    }
}

/// <summary>Turns Whisper output into readable captions: line wrapping and short "reel" captions.</summary>
public static class Captioner
{
    public static string Wrap(string text, int maxChars, int maxLines)
    {
        text = Regex.Replace(text.Replace("\n", " "), @"\s+", " ").Trim();
        if (maxChars <= 0 || text.Length <= maxChars) return text;
        var words = text.Split(' ');
        maxLines = Math.Max(1, maxLines);
        int lines = Math.Min(maxLines, (int)Math.Ceiling(text.Length / (double)maxChars));
        // smallest width that fits the text in the wanted number of lines gives balanced lines
        List<string> best = Greedy(words, maxChars);
        for (int width = (int)Math.Ceiling(text.Length / (double)lines); width <= maxChars * 2; width++)
        {
            var attempt = Greedy(words, width);
            if (attempt.Count <= lines) { best = attempt; break; }
        }
        return string.Join("\n", best);
    }

    static List<string> Greedy(string[] words, int width)
    {
        var lines = new List<string>();
        var cur = new StringBuilder();
        foreach (var w in words)
        {
            if (cur.Length > 0 && cur.Length + 1 + w.Length > width) { lines.Add(cur.ToString()); cur.Clear(); }
            if (cur.Length > 0) cur.Append(' ');
            cur.Append(w);
        }
        if (cur.Length > 0) lines.Add(cur.ToString());
        return lines;
    }

    /// <summary>Normal subtitles: long Whisper segments are split so each cue fits in maxLines lines.</summary>
    public static List<Cue> FromSegments(IEnumerable<Cue> segments, int maxChars, int maxLines)
    {
        var limit = Math.Max(10, (int)(maxChars * Math.Max(1, maxLines) * 0.9));
        var result = new List<Cue>();
        foreach (var seg in segments)
        {
            if (seg.Text.Length <= limit || seg.Words.Count < 2)
            {
                var c = seg.Clone();
                c.Text = Wrap(c.Text, maxChars, maxLines);
                result.Add(c);
                continue;
            }
            var group = new List<Word>();
            int len = 0;
            foreach (var w in seg.Words)
            {
                var wl = w.Text.Trim().Length + 1;
                bool sentenceEnd = group.Count > 0 && Regex.IsMatch(group[^1].Text, @"[.!?]$") && len > limit / 2;
                if (group.Count > 0 && (len + wl > limit || sentenceEnd))
                {
                    result.Add(Make(group, maxChars, maxLines));
                    group.Clear();
                    len = 0;
                }
                group.Add(w);
                len += wl;
            }
            if (group.Count > 0) result.Add(Make(group, maxChars, maxLines));
        }
        FixOverlaps(result);
        return result;
    }

    /// <summary>Reel captions: a few words at a time, cut at pauses and punctuation.</summary>
    public static List<Cue> ReelCaptions(IEnumerable<Cue> segments, int wordsPerCaption, int maxChars = 18)
    {
        var words = segments.SelectMany(s => s.Words).Where(w => w.Text.Trim().Length > 0).ToList();
        var result = new List<Cue>();
        var group = new List<Word>();
        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (group.Count > 0)
            {
                var prev = group[^1];
                bool pause = w.Start - prev.End > 0.45;
                bool punct = Regex.IsMatch(prev.Text.Trim(), @"[.!?,;:]$");
                int chars = group.Sum(x => x.Text.Trim().Length + 1) + w.Text.Trim().Length;
                if (group.Count >= wordsPerCaption || pause || punct || chars > maxChars)
                {
                    result.Add(Make(group, 0, 1));
                    group.Clear();
                }
            }
            group.Add(w);
        }
        if (group.Count > 0) result.Add(Make(group, 0, 1));
        FixOverlaps(result);
        return result;
    }

    static Cue Make(List<Word> group, int maxChars, int maxLines)
    {
        var text = string.Concat(group.Select(w => w.Text)).Trim();
        return new Cue
        {
            Start = group[0].Start,
            End = Math.Max(group[^1].End, group[0].Start + 0.3),
            Text = maxChars > 0 ? Wrap(text, maxChars, maxLines) : text,
            Words = group.Select(w => new Word { Start = w.Start, End = w.End, Text = w.Text }).ToList(),
        };
    }

    public static void FixOverlaps(List<Cue> cues)
    {
        cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (int i = 0; i < cues.Count - 1; i++)
        {
            if (cues[i].End > cues[i + 1].Start) cues[i].End = Math.Max(cues[i].Start + 0.05, cues[i + 1].Start - 0.01);
            // keep short captions on screen a little longer when there is room
            var room = cues[i + 1].Start - cues[i].End;
            if (cues[i].End - cues[i].Start < 0.7 && room > 0) cues[i].End += Math.Min(room - 0.01, 0.7 - (cues[i].End - cues[i].Start));
        }
    }

    /// <summary>Splits one cue in two at the middle word (or the middle of the text).</summary>
    public static (Cue, Cue) Split(Cue c)
    {
        if (c.WordsMatchText && c.Words.Count >= 2)
        {
            int mid = c.Words.Count / 2;
            var a = c.Words.Take(mid).ToList();
            var b = c.Words.Skip(mid).ToList();
            var first = Make(a, 0, 1);
            var second = Make(b, 0, 1);
            first.Start = c.Start;
            first.End = Math.Min(first.End, second.Start);
            second.End = c.End;
            return (first, second);
        }
        var words = c.Text.Replace("\n", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var half = Math.Max(1, words.Length / 2);
        var t = c.Start + (c.End - c.Start) * half / Math.Max(1, words.Length);
        return (new Cue { Start = c.Start, End = t, Text = string.Join(' ', words.Take(half)) },
                new Cue { Start = t, End = c.End, Text = string.Join(' ', words.Skip(half)) });
    }

    public static Cue Merge(Cue a, Cue b) => new()
    {
        Start = Math.Min(a.Start, b.Start),
        End = Math.Max(a.End, b.End),
        Text = (a.Text.Trim() + " " + b.Text.Trim()).Trim(),
        Words = a.Words.Concat(b.Words).Select(w => new Word { Start = w.Start, End = w.End, Text = w.Text }).ToList(),
    };
}
