using System.Text;
using DownloadManager.Models;
using DownloadManager.Services.Conversion;
using DownloadManager.Services.Sftp;
using Xunit;

namespace DownloadManager.Tests;

/// <summary>Profili aggiunti, scelta delle tracce, sottotitoli e nomi scelti dall'utente (logica, senza ffmpeg).</summary>
public class NewPresetsAndNamingTests
{
    private static ProbedStream V(string codec, string profile = "High", string pix = "yuv420p") => new("video", codec, profile, pix, "", true, false);
    private static ProbedStream A(string codec, string lang = "") => new("audio", codec, "", "", lang, false, false, Channels: 6);
    private static ProbedStream S(string codec, string lang = "", bool forced = false) => new("subtitle", codec, "", "", lang, false, false, "", forced);
    private static readonly MediaLayout Mkv = new(MediaContainer.Matroska, false);
    private static readonly MediaLayout FastMp4 = new(MediaContainer.Mp4, true);
    private static readonly IReadOnlyList<ProbedStream> Typical = new[] { V("h264"), A("ac3", "eng"), A("aac", "ita"), S("subrip", "ita"), S("hdmv_pgs_subtitle", "eng") };

    private static ConversionPlan Plan(ConvertPreset p, IReadOnlyList<ProbedStream>? s = null, MediaLayout? l = null, string ext = ".mkv",
        ConvertOptions? o = null, PlanInputs? inputs = null)
        => ConversionPlanner.Plan(s ?? Typical, l ?? Mkv, ext, o ?? new ConvertOptions(p), inputs);

    private static bool Pair(IReadOnlyList<string> args, string k, string v)
    {
        for (int i = 0; i + 1 < args.Count; i++) if (args[i] == k && args[i + 1] == v) return true;
        return false;
    }

    // ---------------- Estrai audio

    [Fact]
    public void ExtractAudio_Auto_TakesItalian()
    {
        var o = Assert.Single(Plan(ConvertPreset.ExtractAudio).Outputs);
        Assert.Contains("0:a:1", o.Attempts[0].Args);
        Assert.Equal(".mp3", o.Extension);
        Assert.False(o.PerTrack);
    }

    [Fact]
    public void ExtractAudio_ChosenTrack()
    {
        var plan = Plan(ConvertPreset.ExtractAudio, o: new ConvertOptions(ConvertPreset.ExtractAudio, Track: new TrackChoice("x", InternalIndex: 0)));
        Assert.Contains("0:a:0", Assert.Single(plan.Outputs).Attempts[0].Args);
    }

    [Fact]
    public void ExtractAudio_AllTracks_OneFileEach_WithLanguage()
    {
        var plan = Plan(ConvertPreset.ExtractAudio, o: new ConvertOptions(ConvertPreset.ExtractAudio, AudioFormat: AudioExtractFormat.Flac, Track: new TrackChoice("t", All: true)));
        Assert.Equal(new[] { ".eng", ".ita" }, plan.Outputs.Select(o => o.NameSuffix));
        Assert.All(plan.Outputs, o => { Assert.True(o.PerTrack); Assert.Equal(".flac", o.Extension); Assert.Contains("flac", o.Attempts[0].Args); });
    }

    [Theory]
    [InlineData(AudioExtractFormat.Mp3, ".mp3", "libmp3lame")]
    [InlineData(AudioExtractFormat.M4a, ".m4a", "aac")]
    [InlineData(AudioExtractFormat.Flac, ".flac", "flac")]
    [InlineData(AudioExtractFormat.Wav, ".wav", "pcm_s16le")]
    [InlineData(AudioExtractFormat.Original, ".mka", "copy")]
    public void ExtractAudio_Formats(AudioExtractFormat f, string ext, string codec)
    {
        var o = Assert.Single(Plan(ConvertPreset.ExtractAudio, o: new ConvertOptions(ConvertPreset.ExtractAudio, AudioFormat: f)).Outputs);
        Assert.Equal(ext, o.Extension);
        Assert.True(Pair(o.Attempts[0].Args, "-c:a", codec));
    }

    // ---------------- Profili video nuovi

    [Fact]
    public void MkvRemux_CopiesEverythingIncludingImageSubs_SkipsMkv()
    {
        var plan = Plan(ConvertPreset.MkvRemux, ext: ".mp4", l: FastMp4);
        var args = plan.Outputs[0].Attempts[0].Args;
        Assert.Equal(".mkv", plan.Outputs[0].Extension);
        Assert.True(Pair(args, "-c", "copy"));
        Assert.Contains("0:s?", args);
        Assert.True(Plan(ConvertPreset.MkvRemux, s: new[] { V("h264"), A("aac", "ita") }).Skip);
    }

    [Fact]
    public void Compat1080_LimitsTo1080pLevel41()
    {
        var args = Plan(ConvertPreset.Compat1080).Outputs[0].Attempts[0].Args;
        Assert.True(Pair(args, "-level:v", "4.1"));
        Assert.Contains(args, a => a.Contains("min(1920,iw)") && a.Contains("min(1080,ih)"));
    }

    [Fact]
    public void Mobile480_OnlyMainAudio()
    {
        var plan = Plan(ConvertPreset.Mobile480);
        var args = plan.Outputs[0].Attempts[0].Args;
        Assert.Contains("0:a:1", args);           // italiano
        Assert.DoesNotContain("0:a:0", args);
        Assert.True(Pair(args, "-b:a:0", "96k"));
        Assert.True(plan.Outputs[0].AlwaysSuffix);
    }

    [Fact]
    public void WebM_Vp9Opus_Vtt()
    {
        var o = Plan(ConvertPreset.WebM).Outputs[0];
        Assert.Equal(".webm", o.Extension);
        Assert.Equal("webm", o.Format);
        Assert.True(Pair(o.Attempts[0].Args, "-c:v", "libvpx-vp9"));
        Assert.True(Pair(o.Attempts[0].Args, "-c:a:0", "libopus"));
        Assert.True(Pair(o.Attempts[0].Args, "-c:s", "webvtt"));
    }

    [Fact]
    public void Av1_SkipsAv1_GpuThenCpu()
    {
        Assert.True(Plan(ConvertPreset.Av1, s: new[] { V("av1", "Main"), A("opus") }).Skip);
        var plan = Plan(ConvertPreset.Av1, o: new ConvertOptions(ConvertPreset.Av1, ConvertEncoder.Gpu));
        var encoders = plan.Outputs[0].Attempts.Select(a => a.Args[a.Args.ToList().IndexOf("-c:v") + 1]).Distinct();
        Assert.Equal(new[] { "av1_nvenc", "av1_qsv", "av1_amf", "libaom-av1" }, encoders);
    }

    [Fact]
    public void AviXvid_MainAudioMp3_NoSubs()
    {
        var o = Plan(ConvertPreset.AviXvid).Outputs[0];
        Assert.Equal(".avi", o.Extension);
        var args = o.Attempts[0].Args;
        Assert.True(Pair(args, "-c:v", "libxvid"));
        Assert.True(Pair(args, "-c:a", "libmp3lame"));
        Assert.Contains("-sn", args);
        Assert.Contains("0:a:1", args);
    }

    // ---------------- Sottotitoli nel video

    [Fact]
    public void Embed_WithoutFiles_IsSkipped()
    {
        Assert.True(Plan(ConvertPreset.EmbedSubtitles).Skip);
    }

    [Fact]
    public void Embed_IntoMkv_KeepsAllAndAddsWithLanguage()
    {
        var files = new[] { new ExternalSubtitle(@"C:\w\sub0.srt", false, "ita", false), new ExternalSubtitle(@"C:\w\sub1.srt", false, "ita", true) };
        var o = Plan(ConvertPreset.EmbedSubtitles, inputs: new PlanInputs(EmbedFiles: files)).Outputs[0];
        Assert.Equal(".mkv", o.Extension);
        var args = o.Attempts[0].Args;
        Assert.True(Pair(args, "-i", @"C:\w\sub0.srt"));
        Assert.Contains("1:0", args);
        Assert.Contains("2:0", args);
        // 2 sottotitoli già nel file: i nuovi sono il 3° e il 4°
        Assert.True(Pair(args, "-metadata:s:s:2", "language=ita"));
        Assert.True(Pair(args, "-disposition:s:3", "forced"));
        Assert.True(Pair(args, "-c:v", "copy"));
        Assert.Equal(2, o.Attempts.Count);   // ripiego in SRT
    }

    [Fact]
    public void Embed_IntoMp4_StaysMp4WithMovText()
    {
        var files = new[] { new ExternalSubtitle(@"C:\w\sub0.srt", false, "eng", false) };
        var o = Plan(ConvertPreset.EmbedSubtitles, s: new[] { V("h264"), A("aac") }, l: FastMp4, ext: ".mp4", inputs: new PlanInputs(EmbedFiles: files)).Outputs[0];
        Assert.Equal(".mp4", o.Extension);
        Assert.True(Pair(o.Attempts[0].Args, "-c:s", "mov_text"));
        Assert.True(Pair(o.Attempts[0].Args, "-disposition:s:0", "default"));
    }

    [Fact]
    public void Burn_TextFile_UsesSubtitlesFilter_ImageUsesOverlay()
    {
        Assert.True(Plan(ConvertPreset.BurnSubtitles).Skip);
        var text = Plan(ConvertPreset.BurnSubtitles, inputs: new PlanInputs(BurnFile: "burn.srt")).Outputs[0].Attempts[0].Args;
        Assert.Contains(text, a => a.EndsWith("subtitles=filename=burn.srt"));
        Assert.Contains("-sn", text);
        var image = Plan(ConvertPreset.BurnSubtitles, inputs: new PlanInputs(BurnImageIndex: 1)).Outputs[0].Attempts[0].Args;
        Assert.Contains(image, a => a.StartsWith("[0:v:0][0:s:1]overlay"));
        Assert.True(Pair(image, "-map", "[v]"));
    }

    [Fact]
    public void ChooseBurn_PrefersChosen_ThenItalianFile_ThenItalianInternal()
    {
        var externals = new[] { new ExternalSubtitle("/m/F.eng.srt", true, "eng", false), new ExternalSubtitle("/m/F.ita.srt", true, "ita", false) };
        Assert.Equal("ita", ConversionPlanner.ChooseBurnSubtitle(Typical, null, externals)!.External!.Language);
        var internalOnly = ConversionPlanner.ChooseBurnSubtitle(Typical, null, Array.Empty<ExternalSubtitle>())!;
        Assert.Equal(0, internalOnly.InternalIndex);
        Assert.False(internalOnly.IsImage);
        var pgs = ConversionPlanner.ChooseBurnSubtitle(Typical, new TrackChoice("x", InternalIndex: 1), externals)!;
        Assert.True(pgs.IsImage);
        Assert.Null(ConversionPlanner.ChooseBurnSubtitle(new[] { V("h264") }, null, Array.Empty<ExternalSubtitle>()));
    }

    // ---------------- Sottotitoli accanto al video

    [Fact]
    public void Sidecars_MatchSameNameWithLanguageAndForced()
    {
        var found = SubtitleSidecars.Find(@"C:\v\Film (2020).mkv",
            new[] { "Film (2020).srt", "Film (2020).ita.srt", "Film (2020).it.forced.ass", "Film (2020).eng.vtt", "Altro.srt", "Film (2020).nfo", "Film (2020) 2.srt" }, false);
        Assert.Equal(new[] { "Film (2020).eng.vtt", "Film (2020).it.forced.ass", "Film (2020).ita.srt", "Film (2020).srt" }, found.Select(f => f.FileName));
        Assert.Equal(("eng", false), (found[0].Language, found[0].Forced));
        Assert.Equal(("ita", true), (found[1].Language, found[1].Forced));
        Assert.Equal("", found[3].Language);
        Assert.Equal(@"C:\v\Film (2020).ita.srt", found[2].Path);
        Assert.Equal("/m/Ep.ita.srt", SubtitleSidecars.Find("/m/Ep.mp4", new[] { "Ep.ita.srt" }, true)[0].Path);
    }

    [Fact]
    public void CopyAsUtf8_FixesWindowsEncoding()
    {
        using var dir = new TempDir();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        File.WriteAllBytes(dir["a.srt"], Encoding.GetEncoding(1252).GetBytes("1\n00:00:01,000 --> 00:00:02,000\nCittà perché\n"));
        SubtitleSidecars.CopyAsUtf8(dir["a.srt"], dir["b.srt"]);
        Assert.Contains("Città perché", File.ReadAllText(dir["b.srt"], Encoding.UTF8));
        // già UTF-8 (con BOM): resta uguale, senza BOM
        File.WriteAllText(dir["c.srt"], "Ciao è", new UTF8Encoding(true));
        SubtitleSidecars.CopyAsUtf8(dir["c.srt"], dir["d.srt"]);
        Assert.Equal("Ciao è", File.ReadAllText(dir["d.srt"]));
        Assert.NotEqual(0xEF, File.ReadAllBytes(dir["d.srt"])[0]);
    }

    // ---------------- Nome scelto dall'utente

    [Fact]
    public void SuggestStem_KeepAddsSuffix_ReplaceKeepsName_ExtractionKeepsName()
    {
        Assert.Equal("Film.web", OutputNaming.SuggestStem(@"C:\v\Film.mkv", new ConvertOptions(ConvertPreset.WebAuto)));
        Assert.Equal("Film", OutputNaming.SuggestStem(@"C:\v\Film.mkv", new ConvertOptions(ConvertPreset.WebAuto, ReplaceOriginal: true)));
        Assert.Equal("Film.720p", OutputNaming.SuggestStem(@"C:\v\Film.mkv", new ConvertOptions(ConvertPreset.Web720, ReplaceOriginal: true)));
        Assert.Equal("Film", OutputNaming.SuggestStem("/m/Film.mkv", new ConvertOptions(ConvertPreset.ExtractAudio)));
    }

    [Theory]
    [InlineData("Film", false, true)]            // tieni l'originale: stesso nome vietato
    [InlineData("film", false, true)]            // anche cambiando solo maiuscole
    [InlineData("Film", true, false)]            // sostituisci: va bene
    [InlineData("Film nuovo", false, false)]
    [InlineData("", false, true)]
    [InlineData("a/b", false, true)]
    [InlineData("a:b", false, true)]
    [InlineData("CON", false, true)]
    [InlineData("Film.", false, true)]
    public void ValidateStem(string stem, bool replace, bool error)
    {
        var problem = OutputNaming.ValidateStem(stem, @"C:\v\Film.mkv", new ConvertOptions(ConvertPreset.WebAuto, ReplaceOriginal: replace));
        Assert.Equal(error, problem != null);
    }

    [Fact]
    public void ValidateStem_ExtractionMayKeepTheSameName()
    {
        Assert.Null(OutputNaming.ValidateStem("Film", @"C:\v\Film.mkv", new ConvertOptions(ConvertPreset.ExtractAudio)));
        Assert.Null(OutputNaming.ValidateStem("Film", @"C:\v\Film.mkv", new ConvertOptions(ConvertPreset.SubtitlesSrt)));
    }

    [Fact]
    public void ResolveCustom_Cases()
    {
        var mp4 = new PlannedOutput(".web", ".mp4", "mp4", Array.Empty<FfmpegAttempt>(), true);
        var keep = new ConvertOptions(ConvertPreset.WebAuto);
        var replace = new ConvertOptions(ConvertPreset.WebAuto, ReplaceOriginal: true);

        Assert.Equal("/m/Mio film.mp4", OutputNaming.ResolveCustom("/m/Film.mkv", mp4, "Mio film", keep, _ => false).Path);
        Assert.Throws<ConvertException>(() => OutputNaming.ResolveCustom("/m/Film.mkv", mp4, "Mio film", keep, p => p == "/m/Mio film.mp4"));
        Assert.Throws<ConvertException>(() => OutputNaming.ResolveCustom("/m/Film.mkv", mp4, "Film", keep, _ => false));

        var inPlace = OutputNaming.ResolveCustom("/m/Film.mp4", mp4, "Film", replace, _ => true);
        Assert.True(inPlace.ReplacesInPlace);
        var renamed = OutputNaming.ResolveCustom("/m/Film.mkv", mp4, "Film HD", replace, _ => false);
        Assert.True(renamed.DeleteSource);
        Assert.Equal("/m/Film HD.mp4", renamed.Path);

        var track = new PlannedOutput(".ita", ".srt", "srt", Array.Empty<FfmpegAttempt>(), false, AlwaysSuffix: true, PerTrack: true);
        Assert.Equal("/m/Sub.ita.srt", OutputNaming.ResolveCustom("/m/Film.mkv", track, "Sub", new ConvertOptions(ConvertPreset.SubtitlesSrt), _ => false).Path);
    }

    [Fact]
    public void Job_EffectiveOptions_CarryNameAndTrack()
    {
        var job = new ConvertJob { SourcePath = @"C:\v\Film.mkv", Options = new ConvertOptions(ConvertPreset.ExtractAudio, AudioFormat: AudioExtractFormat.Flac) };
        job.OutputStem = "  Colonna sonora ";
        job.SelectedTrack = new TrackChoice("auto");
        Assert.Null(job.EffectiveOptions.Track);                // "Automatica" = nessuna scelta
        Assert.Equal("Colonna sonora", job.EffectiveOptions.OutputStem);
        job.SelectedTrack = new TrackChoice("tutte", All: true);
        Assert.True(job.EffectiveOptions.Track!.All);
        Assert.Equal(".‹lingua›.flac", job.OutputExtension);
        Assert.Equal(ConvertJobStatus.Ready, job.Status);
        Assert.True(job.CanStart && job.CanForce && !job.CanPause && job.CanRemove);
    }
}
