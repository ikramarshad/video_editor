namespace VideoEditor;

public sealed record Lang(string Code, string Name, bool Rtl = false)
{
    public override string ToString() => Name;
}

/// <summary>Languages Whisper can hear and M2M100 can translate to (both cover these ~45 common ones and more).</summary>
public static class Languages
{
    public const string Auto = "auto";
    public const string Same = "same";
    public const string RomanUrdu = "roman-ur";

    public static readonly Lang[] Common =
    {
        new("en", "English"), new("ur", "Urdu", true), new("hi", "Hindi"), new("ar", "Arabic", true),
        new("pa", "Punjabi"), new("bn", "Bengali"), new("fa", "Persian", true), new("ps", "Pashto", true),
        new("tr", "Turkish"), new("es", "Spanish"), new("fr", "French"), new("de", "German"),
        new("it", "Italian"), new("pt", "Portuguese"), new("ru", "Russian"), new("uk", "Ukrainian"),
        new("pl", "Polish"), new("nl", "Dutch"), new("sv", "Swedish"), new("da", "Danish"),
        new("no", "Norwegian"), new("fi", "Finnish"), new("el", "Greek"), new("cs", "Czech"),
        new("ro", "Romanian"), new("hu", "Hungarian"), new("he", "Hebrew", true), new("zh", "Chinese"),
        new("ja", "Japanese"), new("ko", "Korean"), new("id", "Indonesian"), new("ms", "Malay"),
        new("th", "Thai"), new("vi", "Vietnamese"), new("tl", "Tagalog"), new("ta", "Tamil"),
        new("te", "Telugu"), new("ml", "Malayalam"), new("mr", "Marathi"), new("gu", "Gujarati"),
        new("sw", "Swahili"), new("af", "Afrikaans"), new("az", "Azerbaijani"), new("kk", "Kazakh"),
        new("uz", "Uzbek"), new("sr", "Serbian"), new("hr", "Croatian"), new("bg", "Bulgarian"),
    };

    /// <summary>Choices for "speech language".</summary>
    public static List<Lang> SpeechChoices() =>
        new[] { new Lang(Auto, "Auto detect") }.Concat(Common).ToList();

    /// <summary>Choices for "subtitles in".</summary>
    public static List<Lang> TargetChoices() =>
        new[] { new Lang(Same, "Same as speech"), new Lang("en", "English"), new Lang(RomanUrdu, "Roman Urdu (aap kaise hain)") }
            .Concat(Common.Where(l => l.Code != "en")).ToList();

    public static string Name(string code) =>
        code == RomanUrdu ? "Roman Urdu" : code == Auto ? "Auto" : code == Same ? "Same as speech"
        : Common.FirstOrDefault(l => l.Code == code)?.Name ?? code;

    public static bool IsRtl(string code) => Common.FirstOrDefault(l => l.Code == code)?.Rtl == true;

    /// <summary>Models that only know English end in ".en".</summary>
    public static bool EnglishOnly(string model) => model.EndsWith(".en", StringComparison.Ordinal);

    /// <summary>large-v3-turbo and distil models were not trained to translate, so English output uses the translator instead.</summary>
    public static bool CanTranslate(string model) => !EnglishOnly(model) && !model.Contains("turbo") && !model.StartsWith("distil");
}
