using System.Text;
using DownloadManager.Models;
using DownloadManager.Services.Conversion;
using DownloadManager.Services.Download;
using DownloadManager.Services.Sftp;
using DownloadManager.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DownloadManager.Tests;

/// <summary>Funzioni aggiunte, provate con ffmpeg vero su video sintetici.</summary>
public class NewFeaturesIntegrationTests
{
    private static readonly Action<ConvertProgress> NoProgress = _ => { };

    private static Task<ConvertOutcome> Local(string file, ConvertOptions o, CancellationToken ct = default) =>
        Media.Converter().ConvertLocalAsync(file, o, NoProgress, ct);

    private static string Srt(string path, string text, Encoding? enc = null)
    {
        File.WriteAllBytes(path, (enc ?? new UTF8Encoding(false)).GetBytes($"1\n00:00:00,000 --> 00:00:05,000\n{text}\n\n"));
        return path;
    }

    /// <summary>Luminosità massima nella parte bassa del fotogramma a 1 s (i sottotitoli stanno lì).</summary>
    private static int MaxBrightnessBottom(string video)
    {
        using var dir = new TempDir();
        var raw = dir["f.gray"];
        var (code, err) = Media.Run(Media.Ffmpeg!, new[] { "-hide_banner", "-loglevel", "error", "-ss", "1", "-i", video, "-frames:v", "1",
            "-vf", "crop=iw:ih/3:0:ih*2/3,scale=160:40", "-f", "rawvideo", "-pix_fmt", "gray", raw });
        Assert.True(code == 0, err);
        return File.ReadAllBytes(raw).Max(b => (int)b);
    }

    private static string[] Black(int seconds = 3, string size = "640x360") =>
        new[] { "-f", "lavfi", "-i", $"color=c=black:s={size}:r=25:d={seconds}", "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}" };

    // ---------------- Sottotitoli

    [FfmpegFact]
    public async Task Embed_SidecarInWindowsEncoding_BecomesTrackWithAccents()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "Film.mkv", Black().Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac" }).ToArray());
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Srt(dir["Film.ita.srt"], "Città perché", Encoding.GetEncoding(1252));
        Srt(dir["Film.eng.forced.srt"], "Hello");

        var opts = new ConvertOptions(ConvertPreset.EmbedSubtitles, OutputStem: "Film con sub");
        var r = await Local(src, opts);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(dir["Film con sub.mkv"], Assert.Single(r.Outputs));
        var subs = (await Media.ProbeAsync(r.Outputs[0])).Where(s => s.Type == "subtitle").ToList();
        Assert.Equal(new[] { "eng", "ita" }, subs.Select(s => s.Language));   // in ordine di nome
        Assert.True(subs[0].IsForced);
        // Il testo accentato è arrivato giusto
        var back = dir["check.srt"];
        Media.Run(Media.Ffmpeg!, new[] { "-hide_banner", "-loglevel", "error", "-i", r.Outputs[0], "-map", "0:s:1", back });
        Assert.Contains("Città perché", File.ReadAllText(back));
        Assert.True(File.Exists(src));
    }

    [FfmpegFact]
    public async Task Embed_ChosenFileFromElsewhere_IntoMp4()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir["altrove"]);
        var src = Media.Make(dir.Path, "Ep.mp4", Black(2).Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-movflags", "+faststart" }).ToArray());
        var sub = Srt(Path.Combine(dir["altrove"], "qualcosa.ita.srt"), "Ciao");
        var choice = new TrackChoice("x", External: new ExternalSubtitle(sub, false, "ita", false));

        var r = await Local(src, new ConvertOptions(ConvertPreset.EmbedSubtitles, Track: choice, ReplaceOriginal: true, OutputStem: "Ep"));

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(src, r.Outputs[0]);                                 // sostituito sul posto, resta MP4
        var s = Assert.Single((await Media.ProbeAsync(src)).Where(x => x.Type == "subtitle"));
        Assert.Equal("mov_text", s.Codec);
        Assert.Equal("ita", s.Language);
    }

    [FfmpegFact]
    public async Task Embed_NoSubtitles_IsSkipped()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "x.mkv", Black(1).Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac" }).ToArray());
        var r = await Local(src, new ConvertOptions(ConvertPreset.EmbedSubtitles));
        Assert.Equal(ConvertOutcomeKind.Skipped, r.Kind);
    }

    [FfmpegFact]
    public async Task Burn_ExternalSrt_IsDrawnInThePicture()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "Film.mkv", Black().Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "ac3" }).ToArray());
        Srt(dir["Film.ita.srt"], "SOTTOTITOLO BEN VISIBILE");
        Assert.True(MaxBrightnessBottom(src) < 40);

        var r = await Local(src, new ConvertOptions(ConvertPreset.BurnSubtitles));

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(dir["Film.mp4"], r.Outputs[0]);
        Assert.True(MaxBrightnessBottom(r.Outputs[0]) > 150, "il testo bianco deve comparire in basso");
        var p = await Media.ProbeAsync(r.Outputs[0]);
        Assert.DoesNotContain(p, s => s.Type == "subtitle");
        Assert.Equal(WebStreamLevel.Ok, WebStreamRules.Evaluate(p).Level);
    }

    [FfmpegFact]
    public async Task Burn_InternalTextTrack()
    {
        using var dir = new TempDir();
        var srt = Srt(dir["in.srt"], "TESTO INTERNO");
        var src = Media.Make(dir.Path, "a.mkv", Black().Concat(new[] { "-i", srt, "-map", "0:v", "-map", "1:a", "-map", "2:s",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-c:s", "ass", "-metadata:s:s:0", "language=ita" }).ToArray());
        File.Delete(srt);

        var r = await Local(src, new ConvertOptions(ConvertPreset.BurnSubtitles, OutputStem: "a.impresso"));

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(dir["a.impresso.mp4"], r.Outputs[0]);
        Assert.True(MaxBrightnessBottom(r.Outputs[0]) > 150);
    }

    [FfmpegFact]
    public async Task Burn_InternalImageTrack_Pgs()
    {
        using var dir = new TempDir();
        var sup = dir["sub.sup"];
        File.WriteAllBytes(sup, Pgs.WhiteBox(720, 576, 160, 480, 400, 40, seconds: 5));
        var src = Media.Make(dir.Path, "bd.mkv", Black(3, "720x576").Concat(new[] { "-i", sup, "-map", "0:v", "-map", "1:a", "-map", "2:s",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-c:s", "copy", "-metadata:s:s:0", "language=ita" }).ToArray());
        var probe = await Media.ProbeAsync(src);
        Assert.Equal("hdmv_pgs_subtitle", probe.Single(s => s.Type == "subtitle").Codec);

        // Automatico: l'unico sottotitolo (italiano) è un'immagine → sovrapposto al video
        var r = await Local(src, new ConvertOptions(ConvertPreset.BurnSubtitles));

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.True(MaxBrightnessBottom(r.Outputs[0]) > 150);
    }

    /// <summary>Sottotitolo PGS (Blu-ray) minimo: un rettangolo bianco da 0 a <c>seconds</c>.</summary>
    private static class Pgs
    {
        public static byte[] WhiteBox(int vw, int vh, int x, int y, int w, int h, int seconds)
        {
            var ms = new MemoryStream();
            void Seg(uint pts, byte type, byte[] data)
            {
                ms.Write(new byte[] { 0x50, 0x47 });
                ms.Write(BE32(pts)); ms.Write(BE32(0));
                ms.WriteByte(type);
                ms.Write(BE16(data.Length));
                ms.Write(data);
            }
            byte[] Pcs(int number, byte state, bool withObject) => Cat(BE16(vw), BE16(vh), new byte[] { 0x10 }, BE16(number),
                new[] { state, (byte)0, (byte)0, (byte)(withObject ? 1 : 0) },
                withObject ? Cat(BE16(0), new byte[] { 0, 0 }, BE16(x), BE16(y)) : Array.Empty<byte>());
            byte[] Wds() => Cat(new byte[] { 1, 0 }, BE16(x), BE16(y), BE16(w), BE16(h));

            var rle = new MemoryStream();
            for (int row = 0; row < h; row++)
            {
                rle.Write(new byte[] { 0x00, (byte)(0xC0 | (w >> 8)), (byte)(w & 0xFF), 0x01 });   // w pixel del colore 1
                rle.Write(new byte[] { 0x00, 0x00 });                                              // fine riga
            }
            var data = Cat(BE16(w), BE16(h), rle.ToArray());
            var ods = Cat(BE16(0), new byte[] { 0, 0xC0 }, new[] { (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length }, data);
            var pds = new byte[] { 0, 0, 0, 16, 128, 128, 0, 1, 235, 128, 128, 255 };

            Seg(0, 0x16, Pcs(0, 0x80, true));
            Seg(0, 0x17, Wds());
            Seg(0, 0x14, pds);
            Seg(0, 0x15, ods);
            Seg(0, 0x80, Array.Empty<byte>());
            uint end = (uint)(seconds * 90000);
            Seg(end, 0x16, Pcs(1, 0x00, false));
            Seg(end, 0x17, Wds());
            Seg(end, 0x80, Array.Empty<byte>());
            return ms.ToArray();
        }

        private static byte[] BE16(int v) => new[] { (byte)(v >> 8), (byte)v };
        private static byte[] BE32(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };
        private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    }

    // ---------------- Profili nuovi

    [FfmpegFact]
    public async Task Compat1080_Downscales4K()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "uhd.mkv", Media.Sources(1, size: "2560x1440").Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "ac3" }).ToArray());
        var r = await Local(src, new ConvertOptions(ConvertPreset.Compat1080));
        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal((1920, 1080), Media.Size(r.Outputs[0]));
    }

    [FfmpegFact]
    public async Task Mobile480_SmallAndSingleAudio()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "m.mkv", Media.Sources(1, size: "1280x720", audioTracks: 2).Concat(new[]
            { "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "ac3" }).ToArray());
        var r = await Local(src, new ConvertOptions(ConvertPreset.Mobile480));
        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(dir["m.480p.mp4"], r.Outputs[0]);
        Assert.Equal((854, 480), Media.Size(r.Outputs[0]));
        Assert.Single((await Media.ProbeAsync(r.Outputs[0])).Where(s => s.Type == "audio"));
    }

    [FfmpegFact]
    public async Task WebM_Av1_Xvid_Mkv_ProduceTheirFormats()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "s.mkv", Media.Sources(1).Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "ac3" }).ToArray());

        var webm = await Local(src, new ConvertOptions(ConvertPreset.WebM));
        Assert.Equal(dir["s.webm"], webm.Outputs[0]);
        var pw = await Media.ProbeAsync(webm.Outputs[0]);
        Assert.Equal("vp9", pw.First(s => s.Type == "video").Codec);
        Assert.Equal("opus", pw.First(s => s.Type == "audio").Codec);

        var av1 = await Local(src, new ConvertOptions(ConvertPreset.Av1, OutputStem: "s.av1"));
        Assert.Equal(ConvertOutcomeKind.Done, av1.Kind);
        Assert.Equal("av1", (await Media.ProbeAsync(av1.Outputs[0])).First(s => s.Type == "video").Codec);

        var avi = await Local(src, new ConvertOptions(ConvertPreset.AviXvid));
        Assert.Equal(dir["s.xvid.avi"], avi.Outputs[0]);
        var pa = await Media.ProbeAsync(avi.Outputs[0]);
        Assert.Equal("mpeg4", pa.First(s => s.Type == "video").Codec);
        Assert.Equal("mp3", pa.First(s => s.Type == "audio").Codec);

        var mp4 = Media.Make(dir.Path, "t.mp4", Media.Sources(1).Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac" }).ToArray());
        var mkv = await Local(mp4, new ConvertOptions(ConvertPreset.MkvRemux, OutputStem: "t.archivio"));
        Assert.Equal(dir["t.archivio.mkv"], mkv.Outputs[0]);
        Assert.Equal(MediaContainer.Matroska, (await MediaLayout.InspectFileAsync(mkv.Outputs[0])).Container);
    }

    [FfmpegFact]
    public async Task ExtractAudio_AllTracks_Flac()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "Film.mkv", Media.Sources(1, audioTracks: 2).Concat(new[]
            { "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "ac3",
              "-metadata:s:a:0", "language=ita", "-metadata:s:a:1", "language=jpn" }).ToArray());
        var r = await Local(src, new ConvertOptions(ConvertPreset.ExtractAudio, AudioFormat: AudioExtractFormat.Flac,
            Track: new TrackChoice("t", All: true), OutputStem: "Colonna"));
        Assert.Equal(new[] { dir["Colonna.ita.flac"], dir["Colonna.jpn.flac"] }, r.Outputs);
        Assert.All(r.Outputs, o => Assert.Equal("flac", Media.ProbeAsync(o).Result.Single(s => s.Type == "audio").Codec));
    }

    // ---------------- Nome scelto

    [FfmpegFact]
    public async Task CustomName_SameAsOriginalWhileKeeping_IsRefused_BeforeWork()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "Film.mkv", Media.Sources(1).Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());
        await Assert.ThrowsAsync<ConvertException>(() => Local(src, new ConvertOptions(ConvertPreset.WebAuto, OutputStem: "Film")));
        File.WriteAllText(dir["Occupato.mp4"], "x");
        await Assert.ThrowsAsync<ConvertException>(() => Local(src, new ConvertOptions(ConvertPreset.WebAuto, OutputStem: "Occupato")));
        Assert.Equal("x", File.ReadAllText(dir["Occupato.mp4"]));
        Assert.Equal(2, Directory.GetFiles(dir.Path).Length);
    }

    [FfmpegFact]
    public async Task CustomName_ReplaceWithNewName_RemovesOriginal()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "vecchio nome.avi", Media.Sources(1).Concat(new[] { "-c:v", "mpeg4", "-c:a", "libmp3lame" }).ToArray());
        var r = await Local(src, new ConvertOptions(ConvertPreset.WebAuto, ReplaceOriginal: true, OutputStem: "Nuovo nome"));
        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(new[] { dir["Nuovo nome.mp4"] }, Directory.GetFiles(dir.Path));
    }

    // ---------------- Pausa

    [FfmpegFact]
    public async Task Pause_FreezesFfmpeg_ResumeFinishes()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "long.mkv", Media.Sources(30, size: "1280x720").Concat(new[] { "-c:v", "mpeg4", "-q:v", "5", "-c:a", "ac3" }).ToArray());
        var gate = new PauseGate();
        double last = 0;
        int pausedOnce = 0;
        var converter = new Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory().CreateLogger("t");
        var conv = new MediaConverter(Media.Ffmpeg!, converter) { DeleteLocal = File.Delete, Gate = gate };
        var task = conv.ConvertLocalAsync(src, new ConvertOptions(ConvertPreset.WebH264), p =>
        {
            if (p.Stage == ConvertStage.Converting) Volatile.Write(ref last, p.Percent);
            if (p.Stage == ConvertStage.Converting && p.Percent >= 5 && Interlocked.Exchange(ref pausedOnce, 1) == 0) gate.Pause();
        }, default);

        var until = DateTime.UtcNow.AddSeconds(60);
        while (!gate.IsPaused && DateTime.UtcNow < until) await Task.Delay(50);
        Assert.True(gate.IsPaused);
        await Task.Delay(800);
        var atPause = Volatile.Read(ref last);
        await Task.Delay(2500);
        Assert.Equal(atPause, Volatile.Read(ref last));      // fermo: nessun avanzamento
        Assert.False(task.IsCompleted);

        gate.Resume();
        var r = await task;
        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.True(Volatile.Read(ref last) > atPause);
    }

    // ---------------- Coda: avvio manuale, Forza, tracce

    private static ConvertTabViewModel NewVm(ConvertPreset preset, AudioExtractFormat format = AudioExtractFormat.Mp3) =>
        new(new FfmpegLocator(NullLogger<FfmpegLocator>.Instance), new AppSettings { ConvertPreset = preset, ConvertAudioFormat = format },
            () => { }, new SftpSessionLimiter(), new SharedState(), NullLogger.Instance);

    private static async Task WaitAsync(Func<bool> cond, int seconds = 90)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!cond())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            await Task.Delay(50);
        }
    }

    [FfmpegFact]
    public async Task Queue_StartOne_OthersStayReady_ForceRunsInParallel()
    {
        using var dir = new TempDir();
        var a = Media.Make(dir.Path, "a.mkv", Media.Sources(20, size: "1280x720").Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());
        var b = Media.Make(dir.Path, "b.mkv", Media.Sources(1).Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());
        var c = Media.Make(dir.Path, "c.mkv", Media.Sources(1).Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());
        var vm = NewVm(ConvertPreset.WebH264);
        await vm.AddLocalAsync(new[] { a, b, c });
        var (ja, jb, jc) = (vm.Jobs[0], vm.Jobs[1], vm.Jobs[2]);
        Assert.Equal("a.web", ja.OutputStem);

        vm.Start(new[] { ja });
        await WaitAsync(() => ja.Status == ConvertJobStatus.Running);
        vm.Start(new[] { jb });
        await Task.Delay(500);
        Assert.Equal(ConvertJobStatus.Queued, jb.Status);         // aspetta il suo turno
        Assert.Equal(ConvertJobStatus.Ready, jc.Status);

        vm.Force(new[] { jc });                                   // parte subito, accanto ad "a"
        await WaitAsync(() => jc.IsDone);
        Assert.True(ja.IsActive);
        Assert.Equal(ConvertJobStatus.Done, jc.Status);

        vm.Stop(new[] { ja });                                    // "b" ora parte da solo
        await WaitAsync(() => jb.IsDone);
        Assert.Equal(ConvertJobStatus.Stopped, ja.Status);
        Assert.True(File.Exists(dir["b.web.mp4"]) && File.Exists(dir["c.web.mp4"]));
        Assert.False(File.Exists(dir["a.web.mp4"]));
    }

    [FfmpegFact]
    public async Task Queue_NameErrorBlocksStart()
    {
        using var dir = new TempDir();
        var a = Media.Make(dir.Path, "a.mkv", Media.Sources(1).Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());
        var vm = NewVm(ConvertPreset.WebAuto);
        await vm.AddLocalAsync(new[] { a });
        var job = vm.Jobs[0];

        job.OutputStem = "a";                                     // uguale all'originale con «Tieni l'originale»
        Assert.True(job.HasNameError);
        Assert.Equal(1, vm.Start(new[] { job }));
        Assert.Equal(ConvertJobStatus.Ready, job.Status);

        job.OutputStem = "a versione web";
        Assert.False(job.HasNameError);
        vm.Start(new[] { job });
        await WaitAsync(() => job.IsFinished);
        Assert.Equal(dir["a versione web.mp4"], Assert.Single(job.Outputs));
    }

    [FfmpegFact]
    public async Task Queue_PauseAndResumeRow()
    {
        using var dir = new TempDir();
        var a = Media.Make(dir.Path, "a.mkv", Media.Sources(20, size: "1280x720").Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());
        var vm = NewVm(ConvertPreset.WebH264);
        await vm.AddLocalAsync(new[] { a });
        var job = vm.Jobs[0];
        vm.Start(new[] { job });
        await WaitAsync(() => job.Status == ConvertJobStatus.Running);
        await Task.Delay(1000);
        vm.Pause(new[] { job });
        Assert.Equal(ConvertJobStatus.Paused, job.Status);
        Assert.True(job.CanResume && job.CanStop && !job.CanRemove);
        await Task.Delay(1500);
        Assert.Equal(ConvertJobStatus.Paused, job.Status);
        vm.Resume(new[] { job });
        await WaitAsync(() => job.IsFinished);
        Assert.Equal(ConvertJobStatus.Done, job.Status);
    }

    [FfmpegFact]
    public async Task Queue_ExtractAudio_ListsTracks_AndUsesTheChosenOne()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "Film.mkv", Media.Sources(1, audioTracks: 2).Concat(new[]
            { "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "ac3",
              "-metadata:s:a:0", "language=ita", "-metadata:s:a:1", "language=jpn" }).ToArray());
        var vm = NewVm(ConvertPreset.ExtractAudio, AudioExtractFormat.M4a);
        await vm.AddLocalAsync(new[] { src });
        var job = vm.Jobs[0];
        await WaitAsync(() => !job.IsInspecting && job.TrackChoices.Count > 0);

        Assert.Equal(4, job.TrackChoices.Count);                   // automatica, 2 tracce, tutte
        Assert.Contains("giapponese", job.TrackChoices[2].Label);
        Assert.Equal("Film", job.OutputStem);                      // estrazione: stesso nome va bene
        job.SelectedTrack = job.TrackChoices[2];
        vm.Start(new[] { job });
        await WaitAsync(() => job.IsFinished);

        Assert.Equal(dir["Film.m4a"], Assert.Single(job.Outputs));
        Assert.Equal("jpn", (await Media.ProbeAsync(job.Outputs[0])).Single(s => s.Type == "audio").Language);
    }

    [FfmpegFact]
    public async Task Queue_Embed_FindsSidecarsAndAcceptsPickedFile()
    {
        using var dir = new TempDir();
        var src = Media.Make(dir.Path, "Ep.mkv", Black(1).Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac" }).ToArray());
        Srt(dir["Ep.ita.srt"], "Ciao");
        var other = Srt(dir["altro.srt"], "Altro");
        var vm = NewVm(ConvertPreset.EmbedSubtitles);
        await vm.AddLocalAsync(new[] { src });
        var job = vm.Jobs[0];
        await WaitAsync(() => !job.IsInspecting && job.TrackChoices.Count > 0);
        Assert.Equal(2, job.TrackChoices.Count);                   // tutti + Ep.ita.srt
        vm.AddSubtitleFile(job, other);
        Assert.Equal(3, job.TrackChoices.Count);
        Assert.Same(job.TrackChoices[2], job.SelectedTrack);

        vm.Start(new[] { job });
        await WaitAsync(() => job.IsFinished);
        Assert.Equal(ConvertJobStatus.Done, job.Status);
        Assert.Equal(dir["Ep.sub.mkv"], job.Outputs[0]);
        Assert.Single((await Media.ProbeAsync(job.Outputs[0])).Where(s => s.Type == "subtitle"));
    }
}
