using System.Globalization;

namespace VideoEditor;

/// <summary>A voice effect: a preset, an optional pitch change and an optional clean-up.</summary>
public sealed record VoiceEffect(string Preset = "none", int Semitones = 0, bool Enhance = false, string AiVoice = "", string AiReference = "", string Mood = "none")
{
    /// <summary>Filters only (no AI voice).</summary>
    public bool HasFilters => Enhance || Mood != "none" || (Preset != "none" && !(Preset == "custom" && Semitones == 0));
    public bool HasAi => AiVoice.Length > 0;
    public bool Active => HasFilters || HasAi;
    public string Describe() =>
        string.Join(" + ", new[]
        {
            HasAi ? "AI voice: " + AiVoices.Label(AiVoice, AiReference) : null,
            Enhance ? "clean voice" : null,
            Mood == "none" ? null : "mood: " + VoiceFx.MoodLabel(Mood).ToLowerInvariant(),
            Preset == "none" ? null : VoiceFx.Label(Preset) + (Preset == "custom" ? $" ({Semitones:+0;-0;0} semitones)" : ""),
        }.Where(x => x != null));
}

/// <summary>Built-in voices for the AI voice changer (short reference clips that ship inside the app).</summary>
public static class AiVoices
{
    public sealed record Voice(string Id, string Label);

    public static readonly Voice[] All =
    {
        new("woman1", "Woman: warm"),
        new("woman2", "Woman: bright"),
        new("woman4", "Woman: lively"),
        new("woman5", "Woman: young"),
        new("woman6", "Woman: soft, breathy"),
        new("woman9", "Woman: clear, steady"),
        new("woman10", "Woman: gentle"),
        new("woman3", "Woman: British, soft"),
        new("woman7", "Woman: British, elegant"),
        new("woman8", "Woman: British, friendly"),
        new("desi_woman1", "Woman: South Asian"),
        new("desi_woman2", "Woman: South Asian, soft"),
        new("man1", "Man: deep"),
        new("man5", "Man: very deep"),
        new("man2", "Man: calm"),
        new("man4", "Man: confident"),
        new("man6", "Man: strong, clear"),
        new("man7", "Man: young"),
        new("man3", "Man: British"),
        new("man8", "Man: British, older"),
        new("man9", "Man: British, light"),
        new("desi_man1", "Man: South Asian"),
        new("desi_man2", "Man: South Asian, calm"),
        new("old_man", "Old man, jolly"),
        new("kid_girl", "Child: girl"),
        new("kid_boy", "Child: boy"),
        new("custom", "Copy a voice from my own audio file..."),
    };

    public static string Label(string id, string reference) =>
        id == "custom" ? "voice from " + System.IO.Path.GetFileName(reference) : All.FirstOrDefault(v => v.Id == id)?.Label ?? id;
}

/// <summary>
/// Voice filters made with FFmpeg only (offline, fast). Pitch effects move the pitch and the tone
/// of the voice; they do not turn it into a different real person.
/// </summary>
public static class VoiceFx
{
    public sealed record Preset(string Id, string Label, int Semitones, string Extra, string Note);

    const string Robot = "afftfilt=real='hypot(re,im)*sin(0)':imag='hypot(re,im)*cos(0)':win_size=512:overlap=0.75,aecho=0.8:0.5:12:0.3,volume=17dB";

    public static readonly Preset[] Presets =
    {
        new("none", "No effect", 0, "", ""),
        new("deep", "Deep voice", -3, "equalizer=f=150:t=q:w=1:g=4", "Lower and fuller."),
        new("man", "Man (from a woman's voice)", -4, "equalizer=f=200:t=q:w=1:g=2", "Lower pitch and tone."),
        new("woman", "Woman (from a man's voice)", 4, "highpass=f=140,equalizer=f=3000:t=q:w=1:g=3", "Higher pitch and tone."),
        new("child", "Child / baby", 7, "highpass=f=220", "Much higher, small voice."),
        new("chipmunk", "Chipmunk (funny)", 10, "", "Very high."),
        new("monster", "Monster", -8, "aecho=0.8:0.6:40:0.25,volume=6dB", "Very low with a little echo."),
        new("robot", "Robot", 0, Robot, "Flat metallic voice."),
        new("radio", "Old radio", 0, "highpass=f=300,lowpass=f=3400,acompressor=threshold=0.125:ratio=4:attack=5:release=100,volume=1.6", "Thin, like a radio."),
        new("phone", "Phone call", 0, "highpass=f=500,lowpass=f=2800,acrusher=bits=10:mode=log:aa=1,volume=1.4", "Like a phone line."),
        new("hall", "Echo / big hall", 0, "aecho=0.8:0.85:60|120:0.35|0.2", "Echo of a big room."),
        new("custom", "Custom pitch", 0, "", "Use the pitch slider."),
    };

    /// <summary>
    /// Simple moods: they change the tone, brightness, energy and shake of the voice. They cannot change
    /// how the words were spoken (that needs the person to speak with that feeling).
    /// </summary>
    public sealed record MoodPreset(string Id, string Label, double Semitones, string Extra);

    public static readonly MoodPreset[] Moods =
    {
        new("none", "Normal", 0, ""),
        new("happy", "Happy, cheerful", 1.5, "equalizer=f=3000:t=q:w=1:g=3,acompressor=threshold=0.1:ratio=2:attack=10:release=150:makeup=1.5"),
        new("excited", "Excited", 2.5, "equalizer=f=3500:t=q:w=1:g=4,acompressor=threshold=0.08:ratio=3:attack=5:release=100:makeup=2,vibrato=f=5:d=0.05"),
        new("sad", "Sad", -1.5, "lowpass=f=4500,equalizer=f=250:t=q:w=1:g=2,volume=-2dB"),
        new("angry", "Angry", 0.5, "acompressor=threshold=0.05:ratio=6:attack=3:release=60:makeup=3,equalizer=f=2500:t=q:w=1:g=5,asoftclip=type=tanh"),
        new("scared", "Scared, shaky", 1, "vibrato=f=7:d=0.25,tremolo=f=6:d=0.25"),
        new("calm", "Calm, soft", -0.5, "lowpass=f=7000,acompressor=threshold=0.2:ratio=2:attack=30:release=300,volume=-1dB"),
        new("whisper", "Whisper", 0, "highpass=f=400,afftfilt=real='hypot(re,im)*cos((random(0)*2-1)*2*3.1416)':imag='hypot(re,im)*sin((random(1)*2-1)*2*3.1416)':win_size=128:overlap=0.8,volume=6dB"),
    };

    public static string MoodLabel(string id) => Moods.FirstOrDefault(m => m.Id == id)?.Label ?? id;

    /// <summary>Less noise and rumble, clearer words, more even loudness.</summary>
    public const string EnhanceChain =
        "highpass=f=80,afftdn=nf=-25,equalizer=f=3500:t=q:w=1.2:g=3,acompressor=threshold=0.089:ratio=3:attack=15:release=250:makeup=2,alimiter=limit=0.95";

    public static string Label(string id) => Presets.FirstOrDefault(p => p.Id == id)?.Label ?? id;

    static string N(double v) => v.ToString("0.#####", CultureInfo.InvariantCulture);

    /// <summary>Pitch change that keeps the speed. rubberband sounds better; the asetrate way works with every FFmpeg.</summary>
    public static string Pitch(double semitones, bool rubberband)
    {
        if (Math.Abs(semitones) < 0.01) return "";
        var r = Math.Pow(2, Math.Clamp(semitones, -12, 12) / 12.0);
        return rubberband
            ? $"rubberband=pitch={N(r)}:pitchq=quality"
            : $"aresample=48000,asetrate={N(48000 * r)},aresample=48000,atempo={N(1 / r)}";
    }

    /// <summary>The FFmpeg filter chain for an effect ("" = nothing to do).</summary>
    public static string Chain(VoiceEffect fx, bool rubberband)
    {
        var parts = new List<string>();
        if (fx.Enhance) parts.Add(EnhanceChain);
        var p = Presets.FirstOrDefault(x => x.Id == fx.Preset);
        var mood = Moods.FirstOrDefault(x => x.Id == fx.Mood);
        double semis = 0;
        if (p != null && p.Id != "none") semis += p.Id == "custom" ? fx.Semitones : p.Semitones;
        if (mood != null) semis += mood.Semitones;
        var pitch = Pitch(Math.Clamp(semis, -12, 12), rubberband);
        if (pitch.Length > 0) parts.Add(pitch);
        if (p != null && p.Extra.Length > 0) parts.Add(p.Extra);
        if (mood != null && mood.Extra.Length > 0) parts.Add(mood.Extra);
        if (parts.Count == 0) return "";
        if ((p != null && p.Id != "none") || (mood != null && mood.Id != "none")) parts.Add("alimiter=limit=0.95");   // loud presets never clip
        parts.Add("aresample=48000");   // one rate for mixing with the music
        return string.Join(",", parts);
    }
}
