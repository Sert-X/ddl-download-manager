using DownloadManager.Models;
using DownloadManager.Services.Conversion;
using DownloadManager.Services.Sftp;
using Xunit;

namespace DownloadManager.Tests;

public class ConversionPlannerTests
{
    private static ProbedStream V(string codec, string profile = "High", string pix = "yuv420p") =>
        new("video", codec, profile, pix, "", true, false);
    private static ProbedStream A(string codec, string lang = "", string title = "", bool def = false) =>
        new("audio", codec, "", "", lang, def, false, title, Channels: 2);
    private static ProbedStream S(string codec, string lang = "", bool forced = false) =>
        new("subtitle", codec, "", "", lang, false, false, "", forced);

    private static readonly MediaLayout FastMp4 = new(MediaContainer.Mp4, FastStart: true);
    private static readonly MediaLayout SlowMp4 = new(MediaContainer.Mp4, FastStart: false);
    private static readonly MediaLayout Mkv = new(MediaContainer.Matroska, false);

    private static ConvertOptions Opt(ConvertPreset p, ConvertEncoder e = ConvertEncoder.Cpu, bool hevcToH264 = true) => new(p, e, hevcToH264);

    private static IReadOnlyList<string> FirstArgs(ConversionPlan plan) => plan.Outputs[0].Attempts[0].Args;

    [Fact]
    public void WebAuto_AlreadyCompatibleFastStartMp4_IsSkipped()
    {
        var plan = ConversionPlanner.Plan(new[] { V("h264"), A("aac", "ita") }, FastMp4, ".mp4", Opt(ConvertPreset.WebAuto));
        Assert.True(plan.Skip);
        Assert.Equal("Già compatibile con il web", plan.SkipReason);
    }

    [Fact]
    public void WebAuto_Mp4WithIndexAtEnd_IsRemuxedWithoutReencoding()
    {
        var plan = ConversionPlanner.Plan(new[] { V("h264"), A("aac") }, SlowMp4, ".mp4", Opt(ConvertPreset.WebAuto));
        Assert.False(plan.Skip);
        var args = FirstArgs(plan);
        Assert.Contains("copy", args);
        Assert.DoesNotContain("libx264", args);
        Assert.Contains("+faststart", args);
    }

    [Fact]
    public void WebAuto_MkvWithMp4Extension_IsNotSkipped()
    {
        // MKV rinominato .mp4: Firefox e Safari non lo aprono
        var plan = ConversionPlanner.Plan(new[] { V("h264"), A("aac") }, Mkv, ".mp4", Opt(ConvertPreset.WebAuto));
        Assert.False(plan.Skip);
    }

    [Fact]
    public void WebAuto_Ac3Audio_CopiesVideoAndConvertsOnlyThatTrack()
    {
        var plan = ConversionPlanner.Plan(new[] { V("h264"), A("aac", "eng"), A("ac3", "jpn") }, Mkv, ".mkv", Opt(ConvertPreset.WebAuto));
        var args = FirstArgs(plan);
        int i = IndexOfPair(args, "-c:v", "copy");
        Assert.True(i >= 0);
        Assert.True(IndexOfPair(args, "-c:a:0", "copy") >= 0);
        Assert.True(IndexOfPair(args, "-c:a:1", "aac") >= 0);
        Assert.Contains("-filter:a:1", args);
        Assert.Contains("AC3", plan.Summary);
        // Ripiego con ricodifica se la copia non riesce
        Assert.Contains(plan.Outputs[0].Attempts, a => a.Args.Contains("libx264"));
    }

    [Fact]
    public void WebAuto_ItalianSecond_GoesFirstAndDefault()
    {
        var plan = ConversionPlanner.Plan(new[] { V("h264"), A("aac", "eng"), A("aac", "ita") }, FastMp4, ".mp4", Opt(ConvertPreset.WebAuto));
        Assert.False(plan.Skip);   // va solo riordinato
        var args = FirstArgs(plan).ToList();
        int first = args.IndexOf("0:a:1"), second = args.IndexOf("0:a:0");
        Assert.True(first >= 0 && second > first, "la traccia italiana (0:a:1) va mappata per prima");
        Assert.True(IndexOfPair(args, "-disposition:a:0", "default") >= 0);
        Assert.Contains("italiano come prima traccia", plan.Summary);
    }

    [Fact]
    public void ItalianDetectedFromTitleToo()
    {
        var order = ConversionPlanner.ItalianFirstOrder(new[] { A("aac", "und", "English"), A("aac", "und", "Italiano 5.1") });
        Assert.Equal(new[] { 1, 0 }, order);
    }

    [Theory]
    [InlineData("hevc", "Main", "yuv420p")]
    [InlineData("h264", "High 10", "yuv420p10le")]
    [InlineData("mpeg4", "Advanced Simple Profile", "yuv420p")]
    [InlineData("mpeg2video", "Main", "yuv420p")]
    [InlineData("vc1", "Advanced", "yuv420p")]
    [InlineData("h264", "High 4:2:2", "yuv422p")]
    public void WebAuto_NonWebVideo_IsTranscodedToH264(string codec, string profile, string pix)
    {
        var plan = ConversionPlanner.Plan(new[] { V(codec, profile, pix), A("aac") }, Mkv, ".mkv", Opt(ConvertPreset.WebAuto));
        var args = FirstArgs(plan);
        Assert.Contains("libx264", args);
        Assert.True(IndexOfPair(args, "-pix_fmt", "yuv420p") >= 0);
        Assert.DoesNotContain(plan.Outputs[0].Attempts, a => IndexOfPair(a.Args, "-c:v", "copy") >= 0);
    }

    [Fact]
    public void WebAuto_HevcKeptWhenRequested_IsCopiedWithHvc1Tag()
    {
        var plan = ConversionPlanner.Plan(new[] { V("hevc", "Main"), A("eac3") }, Mkv, ".mkv", Opt(ConvertPreset.WebAuto, hevcToH264: false));
        var args = FirstArgs(plan);
        Assert.True(IndexOfPair(args, "-c:v", "copy") >= 0);
        Assert.True(IndexOfPair(args, "-tag:v", "hvc1") >= 0);
        Assert.True(IndexOfPair(args, "-c:a:0", "aac") >= 0);
    }

    [Fact]
    public void WebAuto_HevcKeptAndAudioOk_InFastMp4_IsSkipped()
    {
        var plan = ConversionPlanner.Plan(new[] { V("hevc", "Main"), A("aac") }, FastMp4, ".mp4", Opt(ConvertPreset.WebAuto, hevcToH264: false));
        Assert.True(plan.Skip);
    }

    [Fact]
    public void Gpu_TriesGraphicsCardsFirstThenProcessor()
    {
        var plan = ConversionPlanner.Plan(new[] { V("hevc", "Main"), A("aac") }, Mkv, ".mkv", Opt(ConvertPreset.WebAuto, ConvertEncoder.Gpu));
        var encoders = plan.Outputs[0].Attempts.Select(a => a.Args[a.Args.ToList().IndexOf("-c:v") + 1]).Distinct().ToList();
        Assert.Equal(new[] { "h264_nvenc", "h264_qsv", "h264_amf", "libx264" }, encoders);
        Assert.True(plan.Outputs[0].Attempts[0].HwDecode);
    }

    [Fact]
    public void Subtitles_TextKeptAsMovText_ImageExcluded_WithFallbackWithoutSubs()
    {
        var plan = ConversionPlanner.Plan(new[] { V("h264"), A("aac"), S("hdmv_pgs_subtitle", "ita"), S("subrip", "ita") }, Mkv, ".mkv", Opt(ConvertPreset.WebAuto));
        var attempts = plan.Outputs[0].Attempts;
        Assert.Contains("0:s:1", attempts[0].Args);
        Assert.DoesNotContain("0:s:0", attempts[0].Args);
        Assert.True(IndexOfPair(attempts[0].Args, "-c:s", "mov_text") >= 0);
        Assert.Contains("-sn", attempts[1].Args);
        Assert.Contains("1 sottotitolo immagine escluso", plan.Summary);
    }

    [Fact]
    public void AttachedCoverIsNeverTheVideo()
    {
        var cover = new ProbedStream("video", "mjpeg", "", "yuvj420p", "", false, IsAttachedPic: true);
        var plan = ConversionPlanner.Plan(new[] { V("h264"), cover, A("aac") }, FastMp4, ".mp4", Opt(ConvertPreset.WebAuto));
        Assert.True(plan.Skip);
        Assert.All(ConversionPlanner.Plan(new[] { V("h264"), cover, A("ac3") }, Mkv, ".mkv", Opt(ConvertPreset.WebAuto)).Outputs[0].Attempts,
            a => Assert.Contains("0:V:0", a.Args));
    }

    [Fact]
    public void NoVideo_IsSkippedForVideoPresets()
    {
        Assert.True(ConversionPlanner.Plan(new[] { A("aac") }, Mkv, ".mka", Opt(ConvertPreset.WebAuto)).Skip);
        Assert.True(ConversionPlanner.Plan(new[] { A("aac") }, Mkv, ".mka", Opt(ConvertPreset.WebH264)).Skip);
    }

    [Fact]
    public void WebH264_AlwaysReencodesEvenCompatibleFiles()
    {
        var plan = ConversionPlanner.Plan(new[] { V("h264"), A("aac") }, FastMp4, ".mp4", Opt(ConvertPreset.WebH264));
        Assert.False(plan.Skip);
        Assert.Contains("libx264", FirstArgs(plan));
        Assert.True(IndexOfPair(FirstArgs(plan), "-c:a:0", "aac") >= 0);
    }

    [Fact]
    public void Web720_ScalesAndAlwaysAddsSuffix()
    {
        var plan = ConversionPlanner.Plan(new[] { V("h264"), A("aac") }, FastMp4, ".mp4", Opt(ConvertPreset.Web720));
        var output = plan.Outputs[0];
        Assert.True(output.AlwaysSuffix);
        Assert.Equal(".720p", output.NameSuffix);
        Assert.Contains(FirstArgs(plan), a => a.Contains("min(1280,iw)"));
        Assert.True(IndexOfPair(FirstArgs(plan), "-b:a:0", "128k") >= 0);
    }

    [Fact]
    public void WebAudio_CopiesVideoAlways_SkipsWhenAudioFine()
    {
        Assert.True(ConversionPlanner.Plan(new[] { V("hevc", "Main"), A("aac") }, FastMp4, ".mp4", Opt(ConvertPreset.WebAudio)).Skip);
        var plan = ConversionPlanner.Plan(new[] { V("h264", "High 10", "yuv420p10le"), A("dts") }, Mkv, ".mkv", Opt(ConvertPreset.WebAudio));
        Assert.All(plan.Outputs[0].Attempts, a => Assert.True(IndexOfPair(a.Args, "-c:v", "copy") >= 0));
        Assert.True(IndexOfPair(FirstArgs(plan), "-c:a:0", "aac") >= 0);
    }

    [Fact]
    public void Mp4Remux_CopiesEverything_SkipsReadyMp4()
    {
        Assert.True(ConversionPlanner.Plan(new[] { V("h264"), A("ac3") }, FastMp4, ".mp4", Opt(ConvertPreset.Mp4Remux)).Skip);
        var plan = ConversionPlanner.Plan(new[] { V("h264"), A("ac3") }, Mkv, ".mkv", Opt(ConvertPreset.Mp4Remux));
        Assert.All(plan.Outputs[0].Attempts, a =>
        {
            Assert.DoesNotContain("libx264", a.Args);
            Assert.DoesNotContain("aac", a.Args);
        });
    }

    [Fact]
    public void HevcSmall_SkipsHevc_EncodesOthersWithHvc1()
    {
        Assert.True(ConversionPlanner.Plan(new[] { V("hevc", "Main"), A("aac") }, Mkv, ".mkv", Opt(ConvertPreset.HevcSmall)).Skip);
        var plan = ConversionPlanner.Plan(new[] { V("h264"), A("ac3"), A("dts") }, Mkv, ".mkv", Opt(ConvertPreset.HevcSmall));
        var args = FirstArgs(plan);
        Assert.Contains("libx265", args);
        Assert.True(IndexOfPair(args, "-tag:v", "hvc1") >= 0);
        Assert.True(IndexOfPair(args, "-c:a:0", "copy") >= 0);   // AC3 sta nell'MP4
        Assert.True(IndexOfPair(args, "-c:a:1", "aac") >= 0);    // DTS no
    }

    [Fact]
    public void Mp3_UsesItalianTrack()
    {
        var plan = ConversionPlanner.Plan(new[] { V("h264"), A("ac3", "eng"), A("ac3", "ita") }, Mkv, ".mkv", Opt(ConvertPreset.ExtractAudio));
        var output = Assert.Single(plan.Outputs);
        Assert.Equal(".mp3", output.Extension);
        Assert.Contains("0:a:1", output.Attempts[0].Args);
        Assert.Contains("libmp3lame", output.Attempts[0].Args);
        Assert.False(output.HasVideo);
    }

    [Fact]
    public void Srt_OneFilePerTextTrack_WithLanguageForcedAndDuplicates()
    {
        var plan = ConversionPlanner.Plan(new[] { V("h264"), A("aac"),
            S("subrip", "ita"), S("ass", "ita", forced: true), S("hdmv_pgs_subtitle", "eng"), S("subrip", "ita"), S("subrip", "") },
            Mkv, ".mkv", Opt(ConvertPreset.SubtitlesSrt));
        Assert.Equal(new[] { ".ita", ".ita.forced", ".ita.4", ".und" }, plan.Outputs.Select(o => o.NameSuffix));
        Assert.All(plan.Outputs, o => Assert.True(o.AlwaysSuffix));
        Assert.Contains("0:s:3", plan.Outputs[2].Attempts[0].Args);
        Assert.Contains("1 immagine saltati", plan.Summary);
    }

    [Fact]
    public void Srt_OnlyImageSubtitles_IsSkippedWithReason()
    {
        var plan = ConversionPlanner.Plan(new[] { V("h264"), S("dvd_subtitle") }, Mkv, ".mkv", Opt(ConvertPreset.SubtitlesSrt));
        Assert.True(plan.Skip);
        Assert.Contains("immagine", plan.SkipReason);
    }

    [Fact]
    public void ExtractionPresetsNeverReplaceOriginal()
    {
        Assert.False(new ConvertOptions(ConvertPreset.ExtractAudio, ReplaceOriginal: true).EffectiveReplace);
        Assert.False(new ConvertOptions(ConvertPreset.SubtitlesSrt, ReplaceOriginal: true).EffectiveReplace);
        Assert.False(new ConvertOptions(ConvertPreset.Web720, ReplaceOriginal: true).EffectiveReplace);
        Assert.True(new ConvertOptions(ConvertPreset.WebAuto, ReplaceOriginal: true).EffectiveReplace);
    }

    [Fact]
    public void EveryPresetHasAnOption()
    {
        foreach (ConvertPreset p in Enum.GetValues<ConvertPreset>())
        {
            Assert.Equal(p, ConvertPresetOption.For(p).Preset);
            Assert.NotEqual(p.ToString(), ConvertPresetOption.ShortName(p));
        }
    }

    private static int IndexOfPair(IReadOnlyList<string> args, string key, string value)
    {
        for (int i = 0; i + 1 < args.Count; i++)
            if (args[i] == key && args[i + 1] == value) return i;
        return -1;
    }
}
