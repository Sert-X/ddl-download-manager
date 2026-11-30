using DownloadManager.Models;
using DownloadManager.Services.Conversion;
using DownloadManager.Services.Sftp;
using Xunit;

namespace DownloadManager.Tests;

/// <summary>Conversioni vere con ffmpeg su video sintetici di pochi secondi.</summary>
public class MediaConverterTests
{
    private static readonly Action<ConvertProgress> NoProgress = _ => { };

    private static Task<ConvertOutcome> Local(string file, ConvertPreset preset, bool replace = false,
        ConvertEncoder encoder = ConvertEncoder.Cpu, bool hevcToH264 = true, CancellationToken ct = default)
        => Media.Converter().ConvertLocalAsync(file, new ConvertOptions(preset, encoder, hevcToH264, replace), NoProgress, ct);

    /// <summary>MKV come quelli dei siti: H.264 + AC3 inglese + AC3 italiano (2ª traccia) + sottotitoli SRT e ASS.</summary>
    private static string MakeTypicalMkv(TempDir dir, string name = "Film.mkv")
    {
        var srt = dir["sub.srt"];
        File.WriteAllText(srt, "1\n00:00:00,500 --> 00:00:02,000\nCiao\n\n");
        var args = Media.Sources(3, audioTracks: 2).Concat(new[]
        {
            "-i", srt, "-i", srt,
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-map", "4:s",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-c:a", "ac3", "-ac", "6", "-c:s:0", "srt", "-c:s:1", "ass",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=ita",
            "-metadata:s:s:0", "language=ita", "-metadata:s:s:1", "language=eng",
            "-disposition:a:0", "default", "-disposition:a:1", "0",
        }).ToArray();
        return Media.Make(dir.Path, name, args);
    }

    [FfmpegFact]
    public async Task WebAuto_TypicalMkv_BecomesWebMp4_OriginalKept()
    {
        using var dir = new TempDir();
        var src = MakeTypicalMkv(dir);
        var hash = Media.Hash(src);

        var r = await Local(src, ConvertPreset.WebAuto);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        var outFile = Assert.Single(r.Outputs);
        Assert.Equal(dir["Film.mp4"], outFile);
        Assert.Equal(hash, Media.Hash(src));                 // originale intatto
        Assert.False(File.Exists(outFile + ".ddlpart"));

        var p = await Media.ProbeAsync(outFile);
        Assert.Equal("h264", p.First(s => s.Type == "video").Codec);
        var audio = p.Where(s => s.Type == "audio").ToList();
        Assert.Equal(2, audio.Count);
        Assert.All(audio, a => Assert.Equal("aac", a.Codec));
        Assert.Equal("ita", audio[0].Language);              // italiano per primo
        Assert.True(audio[0].IsDefault);
        Assert.Equal(2, audio[0].Channels);                  // stereo per il web
        Assert.Equal(2, p.Count(s => s.Type == "subtitle" && s.Codec == "mov_text"));
        Assert.Equal(WebStreamLevel.Ok, WebStreamRules.Evaluate(p).Level);
        Assert.True((await MediaLayout.InspectFileAsync(outFile)).FastStart);
        Assert.Contains("Verificato", r.Detail);
    }

    [FfmpegFact]
    public async Task WebAuto_AlreadyCompatible_IsSkippedAndUntouched()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "ok.mp4", Media.Sources(2).Concat(new[]
            { "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart" }).ToArray());
        var hash = Media.Hash(src);

        var r = await Local(src, ConvertPreset.WebAuto, replace: true);

        Assert.Equal(ConvertOutcomeKind.Skipped, r.Kind);
        Assert.Equal(hash, Media.Hash(src));
        Assert.Single(Directory.GetFiles(dir.Path));
    }

    [FfmpegFact]
    public async Task WebAuto_Mp4WithIndexAtEnd_IsFixedInPlace()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "slow.mp4", Media.Sources(2).Concat(new[]
            { "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac" }).ToArray());
        Assert.False((await MediaLayout.InspectFileAsync(src)).FastStart);

        var r = await Local(src, ConvertPreset.WebAuto, replace: true);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(src, Assert.Single(r.Outputs));
        Assert.True((await MediaLayout.InspectFileAsync(src)).FastStart);
        Assert.Single(Directory.GetFiles(dir.Path));
    }

    [FfmpegFact]
    public async Task WebAuto_Hevc_ReplacesOriginalWithH264()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "hevc.mp4", Media.Sources(2).Concat(new[]
            { "-c:v", "libx265", "-preset", "ultrafast", "-x265-params", "log-level=error", "-tag:v", "hvc1", "-c:a", "aac" }).ToArray());

        var r = await Local(src, ConvertPreset.WebAuto, replace: true);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(src, Assert.Single(r.Outputs));
        Assert.Single(Directory.GetFiles(dir.Path));
        Assert.Equal("h264", (await Media.ProbeAsync(src)).First(s => s.Type == "video").Codec);
    }

    [FfmpegFact]
    public async Task WebAuto_Hevc_KeptWhenOptionOff()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "hevc.mkv", Media.Sources(2).Concat(new[]
            { "-c:v", "libx265", "-preset", "ultrafast", "-x265-params", "log-level=error", "-c:a", "ac3" }).ToArray());

        var r = await Local(src, ConvertPreset.WebAuto, hevcToH264: false);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        var p = await Media.ProbeAsync(r.Outputs[0]);
        Assert.Equal("hevc", p.First(s => s.Type == "video").Codec);
        Assert.Equal("aac", p.First(s => s.Type == "audio").Codec);
    }

    [FfmpegFact]
    public async Task WebAuto_H264TenBit_BecomesEightBit()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "anime.mkv", Media.Sources(2).Concat(new[]
            { "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p10le", "-c:a", "flac" }).ToArray());
        Assert.Contains("10", (await Media.ProbeAsync(src)).First(s => s.Type == "video").PixFmt);

        var r = await Local(src, ConvertPreset.WebAuto);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        var p = await Media.ProbeAsync(r.Outputs[0]);
        var v = p.First(s => s.Type == "video");
        Assert.Equal("yuv420p", v.PixFmt);
        Assert.Equal(WebStreamLevel.Ok, WebStreamRules.Evaluate(p).Level);
    }

    [FfmpegFact]
    public async Task WebAuto_XvidAviWithOddSize_IsTranscoded()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "old.avi", Media.Sources(2, size: "321x241").Concat(new[]
            { "-c:v", "mpeg4", "-vtag", "xvid", "-c:a", "libmp3lame" }).ToArray());

        var r = await Local(src, ConvertPreset.WebAuto);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(dir["old.mp4"], r.Outputs[0]);
        var (w, h) = Media.Size(r.Outputs[0]);
        Assert.True(w % 2 == 0 && h % 2 == 0);
        Assert.Equal(WebStreamLevel.Ok, WebStreamRules.Evaluate(await Media.ProbeAsync(r.Outputs[0])).Level);
    }

    [FfmpegFact]
    public async Task WebAuto_InterlacedMpeg2Ts_IsTranscoded()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "tv.ts", Media.Sources(2, size: "720x576").Concat(new[]
            { "-vf", "setfield=tff", "-c:v", "mpeg2video", "-flags", "+ilme+ildct", "-c:a", "mp2" }).ToArray());

        var r = await Local(src, ConvertPreset.WebAuto, replace: true);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(dir["tv.mp4"], r.Outputs[0]);
        Assert.False(File.Exists(src));                      // .ts sostituito dal .mp4
        Assert.Equal(WebStreamLevel.Ok, WebStreamRules.Evaluate(await Media.ProbeAsync(r.Outputs[0])).Level);
    }

    [FfmpegFact]
    public async Task Gpu_FallsBackToProcessorWhenNeeded()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "x.mkv", Media.Sources(2).Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());

        var r = await Local(src, ConvertPreset.WebH264, encoder: ConvertEncoder.Gpu);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal("h264", (await Media.ProbeAsync(r.Outputs[0])).First(s => s.Type == "video").Codec);
    }

    [FfmpegFact]
    public async Task Web720_DownscalesFullHd_KeepsOriginal()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "big.mp4", Media.Sources(1, size: "1920x1080").Concat(new[]
            { "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart" }).ToArray());

        var r = await Local(src, ConvertPreset.Web720, replace: true);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(dir["big.720p.mp4"], r.Outputs[0]);
        Assert.True(File.Exists(src));
        Assert.Equal((1280, 720), Media.Size(r.Outputs[0]));
    }

    [FfmpegFact]
    public async Task Web720_SmallVideoIsNotUpscaled()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "small.mkv", Media.Sources(1, size: "640x360").Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac" }).ToArray());
        var r = await Local(src, ConvertPreset.Web720);
        Assert.Equal((640, 360), Media.Size(r.Outputs[0]));
    }

    [FfmpegFact]
    public async Task WebAudio_KeepsVideoBitExact_FixesAudio()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "a.mkv", Media.Sources(2).Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p10le", "-c:a", "ac3" }).ToArray());

        var r = await Local(src, ConvertPreset.WebAudio);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        var p = await Media.ProbeAsync(r.Outputs[0]);
        Assert.Equal("yuv420p10le", p.First(s => s.Type == "video").PixFmt);   // video non toccato
        Assert.Equal("aac", p.First(s => s.Type == "audio").Codec);
    }

    [FfmpegFact]
    public async Task Mp4Remux_KeepsAc3()
    {
        using var dir = new TempDir();
        var src = MakeTypicalMkv(dir);
        var r = await Local(src, ConvertPreset.Mp4Remux, replace: true);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(dir["Film.mp4"], r.Outputs[0]);
        Assert.False(File.Exists(src));
        var audio = (await Media.ProbeAsync(r.Outputs[0])).Where(s => s.Type == "audio").ToList();
        Assert.All(audio, a => Assert.Equal("ac3", a.Codec));
        Assert.Equal("ita", audio[0].Language);
    }

    [FfmpegFact]
    public async Task HevcSmall_ProducesHevcMp4()
    {
        using var dir = new TempDir();
        var src = MakeTypicalMkv(dir);
        var r = await Local(src, ConvertPreset.HevcSmall);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(dir["Film.mp4"], r.Outputs[0]);
        var p = await Media.ProbeAsync(r.Outputs[0]);
        Assert.Equal("hevc", p.First(s => s.Type == "video").Codec);
        Assert.All(p.Where(s => s.Type == "audio"), a => Assert.Equal("ac3", a.Codec));
    }

    [FfmpegFact]
    public async Task Mp3_ExtractsItalianTrack()
    {
        using var dir = new TempDir();
        var src = MakeTypicalMkv(dir);
        var r = await Local(src, ConvertPreset.ExtractAudio, replace: true);   // replace ignorato

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(dir["Film.mp3"], r.Outputs[0]);
        Assert.True(File.Exists(src));
        var p = await Media.ProbeAsync(r.Outputs[0]);
        Assert.Equal("mp3", Assert.Single(p, s => s.Type == "audio").Codec);
        Assert.Contains("italiano", r.Message);
    }

    [FfmpegFact]
    public async Task Srt_ExtractsEachTextTrack()
    {
        using var dir = new TempDir();
        var src = MakeTypicalMkv(dir);
        var r = await Local(src, ConvertPreset.SubtitlesSrt);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(new[] { dir["Film.ita.srt"], dir["Film.eng.srt"] }, r.Outputs);
        Assert.Contains("Ciao", File.ReadAllText(dir["Film.ita.srt"]));
        Assert.Contains("Ciao", File.ReadAllText(dir["Film.eng.srt"]));   // ASS convertito in SRT
    }

    [FfmpegFact]
    public async Task CorruptFile_FailsAndLeavesItAlone()
    {
        using var dir = new TempDir();
        var src = dir["broken.mkv"];
        File.WriteAllBytes(src, Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7)).ToArray());
        var hash = Media.Hash(src);

        var r = await Local(src, ConvertPreset.WebAuto, replace: true);

        Assert.Equal(ConvertOutcomeKind.Failed, r.Kind);
        Assert.Equal(hash, Media.Hash(src));
        Assert.Single(Directory.GetFiles(dir.Path));
    }

    [FfmpegFact]
    public async Task Cancel_DuringConversion_KeepsOriginalAndCleansUp()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "long.mkv", Media.Sources(30, size: "1280x720").Concat(new[] { "-c:v", "mpeg4", "-q:v", "5", "-c:a", "ac3" }).ToArray());
        var hash = Media.Hash(src);
        using var cts = new CancellationTokenSource();

        var task = Media.Converter().ConvertLocalAsync(src, new ConvertOptions(ConvertPreset.WebH264, ReplaceOriginal: true),
            p => { if (p.Stage == ConvertStage.Converting && p.Percent >= 5) cts.Cancel(); }, cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(hash, Media.Hash(src));
        await Task.Delay(300);   // il processo ffmpeg chiuso libera il file
        Assert.Equal(new[] { src }, Directory.GetFiles(dir.Path));
    }

    [FfmpegFact]
    public async Task Progress_ReportsConversionPercent()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "p.mkv", Media.Sources(10).Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());
        var stages = new List<ConvertProgress>();
        var r = await Media.Converter().ConvertLocalAsync(src, new ConvertOptions(ConvertPreset.WebAuto), p => { lock (stages) stages.Add(p); }, default);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Contains(stages, p => p.Stage == ConvertStage.Analyzing);
        Assert.Contains(stages, p => p.Stage == ConvertStage.Converting && p.Percent > 0);
        Assert.Contains(stages, p => p.Stage == ConvertStage.Verifying);
    }

    [FfmpegFact]
    public async Task SharedSlot_IsAcquiredAndReleased()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "s.mkv", Media.Sources(1).Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "ac3" }).ToArray());
        int acquired = 0, released = 0;
        var converter = new MediaConverter(Media.Ffmpeg!, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
        {
            AcquireSlot = _ => { acquired++; return Task.FromResult<IDisposable>(new Release(() => released++)); }
        };
        var r = await converter.ConvertLocalAsync(src, new ConvertOptions(ConvertPreset.WebAuto), NoProgress, default);
        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(1, acquired);
        Assert.Equal(1, released);
    }

    [FfmpegFact]
    public async Task Layout_DetectsMp4FastStartMkvAndUnknown()
    {
        using var dir = new TempDir();
        string[] enc = { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac" };
        var fast = Media.Make(dir.Path, "fast.mp4", Media.Sources(1).Concat(enc).Concat(new[] { "-movflags", "+faststart" }).ToArray());
        var slow = Media.Make(dir.Path, "slow.mp4", Media.Sources(1).Concat(enc).ToArray());
        var mkv = Media.Make(dir.Path, "a.mkv", Media.Sources(1).Concat(enc).ToArray());
        File.WriteAllText(dir["x.txt"], "non un video");

        Assert.Equal(new MediaLayout(MediaContainer.Mp4, true), await MediaLayout.InspectFileAsync(fast));
        Assert.Equal(new MediaLayout(MediaContainer.Mp4, false), await MediaLayout.InspectFileAsync(slow));
        Assert.Equal(MediaContainer.Matroska, (await MediaLayout.InspectFileAsync(mkv)).Container);
        Assert.Equal(MediaLayout.Unknown, await MediaLayout.InspectFileAsync(dir["x.txt"]));
    }

    private sealed class Release(Action a) : IDisposable { public void Dispose() => a(); }

    // ============================================================
    //  SERVER (finto: una cartella del PC)
    // ============================================================

    private static Task<ConvertOutcome> Remote(FolderRemoteFiles fs, string path, ConvertPreset preset, bool replace, TempDir work)
        => Media.Converter().ConvertRemoteAsync(fs, path, new ConvertOptions(preset, ReplaceOriginal: replace), work.Path, NoProgress, default);

    [FfmpegFact]
    public async Task Remote_MkvReplace_UploadsMp4AndRemovesMkv()
    {
        using var server = new TempDir();
        using var work = new TempDir();
        Directory.CreateDirectory(server["Serie"]);
        File.Move(MakeTypicalMkv(server), Path.Combine(server["Serie"], "Ep 01.mkv"));
        var fs = new FolderRemoteFiles(server.Path);

        var r = await Remote(fs, "/Serie/Ep 01.mkv", ConvertPreset.WebAuto, replace: true, work);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal("/Serie/Ep 01.mp4", Assert.Single(r.Outputs));
        Assert.False(fs.Exists("/Serie/Ep 01.mkv"));
        Assert.False(fs.Exists("/Serie/Ep 01.mp4.ddlpart"));
        Assert.Equal(WebStreamLevel.Ok, WebStreamRules.Evaluate(await Media.ProbeAsync(fs.Local("/Serie/Ep 01.mp4"))).Level);
        Assert.Empty(Directory.GetFileSystemEntries(work.Path));    // file temporanei del PC tolti
    }

    [FfmpegFact]
    public async Task Remote_SameNameReplace_SwapsSafely()
    {
        using var server = new TempDir();
        using var work = new TempDir();
        Media.Make(server.Path, "f.mp4", Media.Sources(2).Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "ac3" }).ToArray());
        var fs = new FolderRemoteFiles(server.Path);

        var r = await Remote(fs, "/f.mp4", ConvertPreset.WebAuto, replace: true, work);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(new[] { server["f.mp4"] }, Directory.GetFiles(server.Path));   // niente .ddlold/.ddlpart
        Assert.Equal("aac", (await Media.ProbeAsync(server["f.mp4"])).First(s => s.Type == "audio").Codec);
    }

    [FfmpegFact]
    public async Task Remote_RenameFailure_RestoresOriginal()
    {
        using var server = new TempDir();
        using var work = new TempDir();
        var src = Media.Make(server.Path, "f.mp4", Media.Sources(2).Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "ac3" }).ToArray());
        var hash = Media.Hash(src);
        var fs = new FolderRemoteFiles(server.Path) { FailRenameTo = "/f.mp4" };

        await Assert.ThrowsAsync<IOException>(() => Remote(fs, "/f.mp4", ConvertPreset.WebAuto, replace: true, work));

        Assert.Equal(new[] { src }, Directory.GetFiles(server.Path));
        Assert.Equal(hash, Media.Hash(src));
    }

    [FfmpegFact]
    public async Task Remote_AlreadyCompatible_IsNotEvenDownloaded()
    {
        using var server = new TempDir();
        using var work = new TempDir();
        Media.Make(server.Path, "ok.mp4", Media.Sources(2).Concat(new[]
            { "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart" }).ToArray());
        var fs = new FolderRemoteFiles(server.Path);

        var r = await Remote(fs, "/ok.mp4", ConvertPreset.WebAuto, replace: true, work);

        Assert.Equal(ConvertOutcomeKind.Skipped, r.Kind);
        Assert.Equal(0, fs.Downloads);
        Assert.Equal(0, fs.Uploads);
    }

    [FfmpegFact]
    public async Task Remote_Keep_DoesNotOverwriteExistingFile()
    {
        using var server = new TempDir();
        using var work = new TempDir();
        MakeTypicalMkv(server, "Film.mkv");
        File.WriteAllText(server["Film.mp4"], "altro file");
        var fs = new FolderRemoteFiles(server.Path);

        var r = await Remote(fs, "/Film.mkv", ConvertPreset.WebAuto, replace: true, work);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal("/Film.web.mp4", r.Outputs[0]);
        Assert.Equal("altro file", File.ReadAllText(server["Film.mp4"]));
        Assert.True(fs.Exists("/Film.mkv"));                          // l'originale resta: c'era già un Film.mp4
        Assert.Contains("esisteva già", r.Message);
    }

    [FfmpegFact]
    public async Task Remote_Srt_UploadsAllTracks()
    {
        using var server = new TempDir();
        using var work = new TempDir();
        MakeTypicalMkv(server, "Film.mkv");
        var fs = new FolderRemoteFiles(server.Path);

        var r = await Remote(fs, "/Film.mkv", ConvertPreset.SubtitlesSrt, replace: false, work);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(new[] { "/Film.ita.srt", "/Film.eng.srt" }, r.Outputs);
        Assert.True(fs.Exists("/Film.mkv"));
    }
}
