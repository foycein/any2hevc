namespace Any2Hevc;

/// <summary>
/// Normalises the many ways a language is written (ISO 639-1/2 B and T codes, English names as Sonarr/Radarr
/// send them, track titles) to one ISO 639-2/B code, so "en", "eng" and "English" all compare equal.
/// </summary>
public static class Languages
{
    public const string English = "eng", Arabic = "ara", Undetermined = "und";

    // code (639-2/B), 639-2/T or other aliases, 639-1, English names (Sonarr/Radarr spellings included)
    static readonly (string Code, string[] Aliases)[] Table =
    {
        ("eng", new[] { "en", "english", "eng" }),
        ("ara", new[] { "ar", "arabic", "arb", "عربي", "العربية" }),
        ("jpn", new[] { "ja", "japanese", "jap", "日本語" }),
        ("kor", new[] { "ko", "korean", "한국어" }),
        ("chi", new[] { "zh", "zho", "chinese", "mandarin", "cmn", "cantonese", "yue", "中文", "zh-cn", "zh-tw", "zh-hans", "zh-hant" }),
        ("spa", new[] { "es", "spanish", "spanish (latino)", "latino", "castilian", "español", "es-419", "es-es", "es-mx" }),
        ("por", new[] { "pt", "portuguese", "portuguese (brazil)", "pob", "pt-br", "pt-pt", "brazilian", "português" }),
        ("fre", new[] { "fr", "fra", "french", "français", "fr-ca", "fr-fr" }),
        ("ger", new[] { "de", "deu", "german", "deutsch" }),
        ("ita", new[] { "it", "italian", "italiano" }),
        ("rus", new[] { "ru", "russian", "русский" }),
        ("hin", new[] { "hi", "hindi" }),
        ("tam", new[] { "ta", "tamil" }),
        ("tel", new[] { "te", "telugu" }),
        ("mal", new[] { "ml", "malayalam" }),
        ("kan", new[] { "kn", "kannada" }),
        ("ben", new[] { "bn", "bengali", "bangla" }),
        ("mar", new[] { "mr", "marathi" }),
        ("pan", new[] { "pa", "punjabi", "panjabi" }),
        ("urd", new[] { "ur", "urdu" }),
        ("tur", new[] { "tr", "turkish", "türkçe" }),
        ("per", new[] { "fa", "fas", "persian", "farsi" }),
        ("heb", new[] { "he", "iw", "hebrew" }),
        ("gre", new[] { "el", "ell", "greek" }),
        ("dut", new[] { "nl", "nld", "dutch", "flemish" }),
        ("swe", new[] { "sv", "swedish", "svenska" }),
        ("nor", new[] { "no", "nb", "nn", "nob", "nno", "norwegian", "norsk" }),
        ("dan", new[] { "da", "danish", "dansk" }),
        ("fin", new[] { "fi", "finnish", "suomi" }),
        ("pol", new[] { "pl", "polish", "polski" }),
        ("cze", new[] { "cs", "ces", "czech" }),
        ("slo", new[] { "sk", "slk", "slovak" }),
        ("hun", new[] { "hu", "hungarian", "magyar" }),
        ("rum", new[] { "ro", "ron", "romanian", "moldavian" }),
        ("bul", new[] { "bg", "bulgarian" }),
        ("hrv", new[] { "hr", "croatian" }),
        ("srp", new[] { "sr", "serbian" }),
        ("bos", new[] { "bs", "bosnian" }),
        ("slv", new[] { "sl", "slovenian", "slovene" }),
        ("ukr", new[] { "uk", "ukrainian" }),
        ("tha", new[] { "th", "thai" }),
        ("vie", new[] { "vi", "vietnamese" }),
        ("ind", new[] { "id", "indonesian" }),
        ("may", new[] { "ms", "msa", "malay" }),
        ("tgl", new[] { "tl", "fil", "tagalog", "filipino" }),
        ("ice", new[] { "is", "isl", "icelandic" }),
        ("lit", new[] { "lt", "lithuanian" }),
        ("lav", new[] { "lv", "latvian" }),
        ("est", new[] { "et", "estonian" }),
        ("cat", new[] { "ca", "catalan" }),
        ("baq", new[] { "eu", "eus", "basque" }),
        ("glg", new[] { "gl", "galician" }),
        ("mac", new[] { "mk", "mkd", "macedonian" }),
        ("alb", new[] { "sq", "sqi", "albanian" }),
        ("arm", new[] { "hy", "hye", "armenian" }),
        ("geo", new[] { "ka", "kat", "georgian" }),
        ("aze", new[] { "az", "azerbaijani" }),
        ("kaz", new[] { "kk", "kazakh" }),
        ("uzb", new[] { "uz", "uzbek" }),
        ("mon", new[] { "mn", "mongolian" }),
        ("afr", new[] { "af", "afrikaans" }),
        ("swa", new[] { "sw", "swahili" }),
        ("amh", new[] { "am", "amharic" }),
        ("kur", new[] { "ku", "kurdish" }),
        ("lat", new[] { "la", "latin" }),
        ("wel", new[] { "cy", "cym", "welsh" }),
        ("gle", new[] { "ga", "irish" }),
        ("roh", new[] { "rm", "romansh" }),
        ("nep", new[] { "ne", "nepali" }),
        ("sin", new[] { "si", "sinhala", "sinhalese" }),
        ("khm", new[] { "km", "khmer" }),
        ("lao", new[] { "lo", "lao" }),
        ("bur", new[] { "my", "mya", "burmese" }),
        ("tib", new[] { "bo", "bod", "tibetan" }),
        ("guj", new[] { "gu", "gujarati" }),
        ("ori", new[] { "or", "oriya", "odia" }),
        ("asm", new[] { "as", "assamese" }),
    };

    static readonly Dictionary<string, string> Lookup = Build();

    static Dictionary<string, string> Build()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (code, aliases) in Table)
        {
            d[code] = code;
            foreach (var a in aliases) d.TryAdd(a, code);
        }
        foreach (var u in new[] { "und", "unk", "unknown", "", "mis", "mul", "zxx", "qaa", "none", "original", "any" })
            d.TryAdd(u, Undetermined);
        return d;
    }

    /// <summary>The ISO 639-2/B code for any spelling; "und" when empty or unknown.</summary>
    public static string Normalize(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return Undetermined;
        var s = language.Trim();
        if (Lookup.TryGetValue(s, out var code)) return code;
        // "en-US", "pt_BR", "eng (US)": try the part before the region.
        var head = s.Split('-', '_', ' ', '(')[0];
        if (head.Length > 0 && Lookup.TryGetValue(head, out code)) return code;
        // A three-letter code we don't list is still a code.
        return s.Length == 3 && s.All(char.IsAsciiLetter) ? s.ToLowerInvariant() : Undetermined;
    }

    public static bool IsKnown(string? language) => Normalize(language) != Undetermined;

    /// <summary>The two-letter code (ISO 639-1) where the language has one: "ja" for "jpn".</summary>
    public static string? TwoLetter(string? language) =>
        Table.FirstOrDefault(t => t.Code == Normalize(language)).Aliases?.FirstOrDefault(a => a.Length == 2);

    public static bool Same(string? a, string? b)
    {
        var x = Normalize(a);
        return x != Undetermined && x == Normalize(b);
    }

    /// <summary>The track's language: its tag, or failing that a language named in its title ("English SDH").</summary>
    public static string OfTrack(string? tag, string? title)
    {
        var lang = Normalize(tag);
        if (lang != Undetermined || string.IsNullOrWhiteSpace(title)) return lang;
        foreach (var word in title.Split(new[] { ' ', '-', '_', '(', ')', '[', ']', '.', ',', '/', '|' }, StringSplitOptions.RemoveEmptyEntries))
        {
            // Only full names here: two-letter codes in titles are too often something else ("HI", "AD").
            if (word.Length < 4 && !word.Equals("eng", StringComparison.OrdinalIgnoreCase) &&
                !word.Equals("ara", StringComparison.OrdinalIgnoreCase) && !word.Equals("jpn", StringComparison.OrdinalIgnoreCase)) continue;
            var code = Normalize(word);
            if (code != Undetermined) return code;
        }
        return Undetermined;
    }

    public static string Name(string code) => Normalize(code) switch
    {
        "eng" => "English", "ara" => "Arabic", "jpn" => "Japanese", "kor" => "Korean", "chi" => "Chinese",
        "spa" => "Spanish", "por" => "Portuguese", "fre" => "French", "ger" => "German", "ita" => "Italian",
        "rus" => "Russian", "hin" => "Hindi", "tur" => "Turkish", "und" => "Unknown",
        var c => Table.FirstOrDefault(t => t.Code == c).Aliases?.FirstOrDefault(a => a.Length > 3) is { } n
            ? char.ToUpperInvariant(n[0]) + n[1..] : c,
    };
}
