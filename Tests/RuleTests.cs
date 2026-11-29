using Xunit;

namespace Any2Hevc.Tests;

public class LanguageTests
{
    [Theory]
    [InlineData("en", "eng")]
    [InlineData("ENG", "eng")]
    [InlineData("English", "eng")]
    [InlineData("en-US", "eng")]
    [InlineData("ar", "ara")]
    [InlineData("Arabic", "ara")]
    [InlineData("ja", "jpn")]
    [InlineData("Japanese", "jpn")]
    [InlineData("deu", "ger")]
    [InlineData("German", "ger")]
    [InlineData("fra", "fre")]
    [InlineData("zho", "chi")]
    [InlineData("Portuguese (Brazil)", "por")]
    [InlineData("Spanish (Latino)", "spa")]
    [InlineData("pt_BR", "por")]
    [InlineData("", "und")]
    [InlineData(null, "und")]
    [InlineData("und", "und")]
    [InlineData("Original", "und")]
    [InlineData("xyz", "xyz")]
    public void Normalizes(string? input, string expected) => Assert.Equal(expected, Languages.Normalize(input));

    [Fact]
    public void ReadsLanguageFromTitleWhenUntagged()
    {
        Assert.Equal("eng", Languages.OfTrack("und", "English SDH"));
        Assert.Equal("jpn", Languages.OfTrack("", "Japanese 2.0"));
        Assert.Equal("und", Languages.OfTrack("", "Stereo"));
        Assert.Equal("fre", Languages.OfTrack("fre", "English")); // the tag wins
    }
}

public class TrackPlannerTests
{
    static AudioTrack A(int i, string codec, int ch, string lang, string title = "", bool def = false, string profile = "", bool comment = false, long br = 0) =>
        new() { Index = i, Codec = codec, Channels = ch, Language = lang, Title = title, Default = def, Profile = profile, Comment = comment, BitRate = br };

    static SubtitleTrack S(int i, string codec, string lang, string title = "", bool forced = false, long events = 0, bool sdh = false) =>
        new() { Index = i, Codec = codec, Language = lang, Title = title, Forced = forced, Events = events, HearingImpaired = sdh };

    static MediaInfo M(IEnumerable<AudioTrack> audio, IEnumerable<SubtitleTrack>? subs = null, IEnumerable<AttachmentInfo>? att = null) => new()
    {
        Width = 1920, Height = 1080, VideoCodec = "h264", Duration = 3600,
        Audio = audio.ToList(), Subtitles = (subs ?? Array.Empty<SubtitleTrack>()).ToList(), Attachments = (att ?? Array.Empty<AttachmentInfo>()).ToList(),
    };

    static readonly TrackRules Rules = new();

    [Fact]
    public void Anime_KeepsJapaneseOnly_EnglishStyledSubsAndFonts()
    {
        var m = M(new[]
            {
                A(1, "flac", 2, "jpn", "Japanese", def: true),
                A(2, "aac", 2, "eng", "English Dub"),
                A(3, "aac", 2, "eng", "Commentary"),
            },
            new[]
            {
                S(4, "ass", "eng", "Full Subs", events: 400),
                S(5, "ass", "eng", "Signs & Songs", events: 40),
                S(6, "subrip", "jpn", "Japanese"),
                S(7, "subrip", "spa", "Spanish"),
            },
            new[]
            {
                new AttachmentInfo { Index = 8, FileName = "font.ttf", MimeType = "application/x-truetype-font" },
                new AttachmentInfo { Index = 9, FileName = "cover.jpg", MimeType = "image/jpeg" },
            });
        var p = TrackPlanner.Plan(m, "jpn", Rules);

        var a = Assert.Single(p.Audio);
        Assert.Equal(1, a.Index);
        Assert.True(a.Convert); // FLAC is lossless: shrunk to E-AC-3
        Assert.Equal(2, a.Channels);

        Assert.Equal(new[] { 4, 5 }, p.Subtitles.Where(s => s.Language == "eng").Select(s => s.Index));
        Assert.True(p.Subtitles.First(s => s.Index == 4).Default);
        Assert.Equal(SubtitleRole.Forced, p.Subtitles.First(s => s.Index == 5).Role);
        Assert.Contains("ara", p.MissingSubtitles);
        // Arabic is missing, so the other languages stay as translation sources.
        Assert.Contains(p.Subtitles, s => s.Index == 6 && s.Role == SubtitleRole.Source);
        Assert.Contains(p.Subtitles, s => s.Index == 7 && s.Role == SubtitleRole.Source);
        Assert.Equal(new[] { 8 }, p.Attachments); // the font, not the cover
    }

    [Fact]
    public void Movie_PrefersExistingDolbyTrackOverConvertingLossless()
    {
        var m = M(new[]
        {
            A(1, "truehd", 8, "eng", "TrueHD Atmos 7.1", def: true),
            A(2, "eac3", 6, "eng", "DD+ 5.1", br: 640_000),
            A(3, "ac3", 6, "fre", "French"),
            A(4, "ac3", 2, "eng", "Director's Commentary"),
        });
        var a = Assert.Single(TrackPlanner.Plan(m, "eng", Rules).Audio);
        Assert.Equal(2, a.Index);
        Assert.False(a.Convert);
    }

    [Fact]
    public void Movie_LosslessOnly_ConvertedTo51()
    {
        var m = M(new[] { A(1, "truehd", 8, "eng", def: true), A(2, "ac3", 6, "ger") });
        var a = Assert.Single(TrackPlanner.Plan(m, "eng", Rules).Audio);
        Assert.Equal(1, a.Index);
        Assert.True(a.Convert);
        Assert.Equal(6, a.Channels);
        Assert.Equal(768_000, a.Bitrate);
    }

    [Fact]
    public void DtsHdMaIsLossless_DtsCoreIsNot()
    {
        Assert.True(A(1, "dts", 6, "eng", profile: "DTS-HD MA").IsLossless);
        Assert.True(A(1, "dts", 8, "eng", profile: "DTS-HD MA + DTS:X").IsLossless);
        Assert.False(A(1, "dts", 6, "eng", profile: "DTS").IsLossless);
        Assert.True(A(1, "pcm_s24le", 2, "eng").IsLossless);
    }

    [Fact]
    public void UnknownOriginal_KeepsEveryLanguage()
    {
        var m = M(new[] { A(1, "aac", 2, "eng", def: true), A(2, "aac", 2, "jpn") });
        var p = TrackPlanner.Plan(m, null, Rules);
        Assert.True(p.OriginalUnknown);
        Assert.Equal(new[] { 1, 2 }, p.Audio.Select(a => a.Index));
    }

    [Fact]
    public void OriginalFlagIsUsedWhenNoLanguageGiven()
    {
        var m = M(new[] { A(1, "aac", 2, "eng", def: true), new AudioTrack { Index = 2, Codec = "aac", Channels = 2, Language = "jpn", Original = true } });
        Assert.Equal(2, Assert.Single(TrackPlanner.Plan(m, null, Rules).Audio).Index);
    }

    [Fact]
    public void UntaggedTrackIsTakenAsOriginal()
    {
        var m = M(new[] { A(1, "aac", 2, "eng", def: true), A(2, "aac", 2, "und") });
        Assert.Equal(2, Assert.Single(TrackPlanner.Plan(m, "jpn", Rules).Audio).Index);
    }

    [Fact]
    public void NeverSilent_DubOnlyFileKeepsItsTrack()
    {
        var m = M(new[] { A(1, "aac", 2, "eng", def: true), A(2, "aac", 2, "ger") });
        var p = TrackPlanner.Plan(m, "jpn", Rules);
        Assert.Equal(1, Assert.Single(p.Audio).Index);
    }

    [Fact]
    public void NeverSilent_EvenIfEverythingLooksLikeCommentary()
    {
        var m = M(new[] { A(1, "aac", 2, "eng", "Commentary") });
        Assert.Single(TrackPlanner.Plan(m, "eng", Rules).Audio);
    }

    [Fact]
    public void NoAudio_IsFine()
    {
        var p = TrackPlanner.Plan(M(Array.Empty<AudioTrack>()), "eng", Rules);
        Assert.Empty(p.Audio);
    }

    [Fact]
    public void DirectorsCutIsNotCommentary()
    {
        Assert.False(TrackPlanner.IsCommentary(A(1, "ac3", 6, "eng", "English - Director's Cut")));
        Assert.True(TrackPlanner.IsCommentary(A(1, "ac3", 2, "eng", "Commentary with the director")));
        Assert.True(TrackPlanner.IsCommentary(A(1, "ac3", 2, "eng", "Audio Description")));
        Assert.True(TrackPlanner.IsCommentary(A(1, "ac3", 2, "eng", "comment", comment: true)));
    }

    [Fact]
    public void Subs_PrefersTextOverPictureAndRegularOverSdh_AndDropsOthersWhenComplete()
    {
        var m = M(new[] { A(1, "ac3", 6, "eng") }, new[]
        {
            S(2, "hdmv_pgs_subtitle", "eng", "English"),
            S(3, "subrip", "eng", "English SDH", sdh: true, events: 900),
            S(4, "subrip", "eng", "English", events: 800),
            S(5, "subrip", "ara", "Arabic"),
            S(6, "subrip", "fre", "French"),
            S(7, "subrip", "eng", "Commentary"),
        });
        var p = TrackPlanner.Plan(m, "eng", Rules);
        Assert.Equal(new[] { 4, 5 }, p.Subtitles.Select(s => s.Index));
        Assert.True(p.Subtitles[0].Default);
        Assert.False(p.Subtitles[1].Default);
        Assert.Empty(p.MissingSubtitles);
    }

    [Fact]
    public void Subs_PictureSubsKeptWhenThatsAllThereIs()
    {
        var m = M(new[] { A(1, "ac3", 6, "eng") }, new[] { S(2, "hdmv_pgs_subtitle", "eng"), S(3, "hdmv_pgs_subtitle", "ara") });
        var p = TrackPlanner.Plan(m, "eng", Rules);
        Assert.Equal(new[] { 2, 3 }, p.Subtitles.Select(s => s.Index));
    }

    [Fact]
    public void Subs_MovTextBecomesSrtInMkv_AndUnsupportedDropped()
    {
        var m = M(new[] { A(1, "aac", 2, "eng") }, new[] { S(2, "mov_text", "eng"), S(3, "eia_608", "eng") });
        var p = TrackPlanner.Plan(m, "eng", Rules);
        var s = Assert.Single(p.Subtitles);
        Assert.True(s.ToSrt);
        Assert.Contains(p.Notes, n => n.Contains("eia_608"));
    }

    [Fact]
    public void Subs_NoLanguageRuleKeepsEverything()
    {
        var m = M(new[] { A(1, "aac", 2, "eng") }, new[] { S(2, "subrip", "eng"), S(3, "subrip", "fre"), S(4, "subrip", "ger") });
        var p = TrackPlanner.Plan(m, "eng", new TrackRules { SubtitleLanguages = Array.Empty<string>() });
        Assert.Equal(3, p.Subtitles.Count);
    }

    [Fact]
    public void FontsDroppedWhenNoStyledSubsKept()
    {
        var m = M(new[] { A(1, "aac", 2, "eng") }, new[] { S(2, "subrip", "eng"), S(3, "ass", "fre") },
            new[] { new AttachmentInfo { Index = 4, FileName = "a.ttf", MimeType = "font/ttf" } });
        var p = TrackPlanner.Plan(m, "eng", new TrackRules { KeepSourcesWhileMissing = false });
        Assert.Empty(p.Attachments);
    }

    [Fact]
    public void ConvertedTitlesNameLanguageAndLayout()
    {
        var m = M(new[] { A(1, "truehd", 8, "jpn") });
        Assert.Equal("Japanese 5.1", TrackPlanner.Plan(m, "jpn", Rules).Audio[0].Title);
    }
}

public class SkipTests
{
    static MediaInfo V(string codec, bool ours = false, int rules = 0, string trc = "", bool dv = false, int dvProfile = 0, double dur = 3600) => new()
    {
        Width = 1920, Height = 1080, VideoCodec = codec, EncodedByUs = ours, RulesVersion = rules, ColorTransfer = trc,
        DolbyVision = dv, DvProfile = dvProfile, Duration = dur, ColorSpace = trc.Length > 0 ? "bt2020nc" : "bt709",
    };

    static readonly AppSettings S = new();

    [Fact] public void H264IsConverted() => Assert.Null(Transcoder.SkipReason(V("h264"), S));
    [Fact] public void OurCurrentEncodeIsSkipped() => Assert.Equal("Already re-encoded", Transcoder.SkipReason(V("hevc", true, Transcoder.RulesVersion), S));
    [Fact] public void OurOldEncodeIsRedone() => Assert.Null(Transcoder.SkipReason(V("hevc", true, 0), S));
    [Fact] public void OurOldEncodeKeptWhenRedoOff() => Assert.NotNull(Transcoder.SkipReason(V("hevc", true, 0), new AppSettings { RedoOldEncodes = false }));
    [Fact] public void OtherHevcConverted() => Assert.Null(Transcoder.SkipReason(V("hevc"), S));
    [Fact] public void Hdr10Converted() => Assert.Null(Transcoder.SkipReason(V("hevc", trc: "smpte2084"), S));
    [Fact] public void DolbyVision8Converted() => Assert.Null(Transcoder.SkipReason(V("hevc", trc: "smpte2084", dv: true, dvProfile: 8), S));
    [Fact]
    public async Task DolbyVision5ConvertedWhereVulkanWorks()
    {
        TestEnv.Init();
        var expected = await Transcoder.DolbyVisionWorksAsync() ? null : "Dolby Vision 5 needs a graphics card with Vulkan";
        Assert.Equal(expected, Transcoder.SkipReason(V("hevc", dv: true, dvProfile: 5), S));
    }
    [Fact] public void DolbyVision5CountsAsHdr() => Assert.Equal("HDR", Transcoder.SkipReason(V("hevc", dv: true, dvProfile: 5), new AppSettings { ConvertHdr = false }));
    [Fact] public void HdrSkippedWhenOff() => Assert.Equal("HDR", Transcoder.SkipReason(V("hevc", trc: "smpte2084"), new AppSettings { ConvertHdr = false }));
    [Fact] public void ShortClipSkipped() => Assert.NotNull(Transcoder.SkipReason(V("h264", dur: 30), S));
    [Fact] public void Av1Converted() => Assert.Null(Transcoder.SkipReason(V("av1"), S));
    [Fact] public void NoVideoSkipped() => Assert.Equal("No video", Transcoder.SkipReason(new MediaInfo(), S));
}

public class SettingsTests
{
    [Fact]
    public void Version1SettingsMoveToNewDefaultsOnce()
    {
        var dir = TestEnv.NewDir("settings");
        var path = Path.Combine(dir, "settings.json");
        File.WriteAllText(path, """{"Folders":["D:\\Movies"],"Encoder":1,"Handling":0,"BackupFolder":"E:\\b","TargetVmaf":96}""");
        var s = AppSettings.Load(path);
        Assert.Equal(EncoderKind.Auto, s.Encoder);
        Assert.Equal(OriginalHandling.Delete, s.Handling);
        Assert.Equal(96, s.TargetVmaf);
        Assert.Equal("D:\\Movies", Assert.Single(s.Folders));
        s.Handling = OriginalHandling.MoveToBackup;
        s.Save(path);
        Assert.Equal(OriginalHandling.MoveToBackup, AppSettings.Load(path).Handling); // not migrated twice
    }

    [Fact]
    public void CorruptSettingsFallBackToDefaults()
    {
        var dir = TestEnv.NewDir("settings");
        var path = Path.Combine(dir, "settings.json");
        File.WriteAllText(path, "{not json");
        var s = AppSettings.Load(path);
        Assert.Equal(EncoderKind.Auto, s.Encoder);
        Assert.Equal(new[] { "eng", "ara" }, s.SubtitleLanguages);
    }
}
