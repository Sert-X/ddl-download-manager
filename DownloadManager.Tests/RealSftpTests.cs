using DownloadManager.Models;
using DownloadManager.Services.Conversion;
using DownloadManager.Services.Download;
using DownloadManager.Services.Sftp;
using DownloadManager.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DownloadManager.Tests;

/// <summary>
/// Conversioni su un server SFTP vero (connessione SSH.NET dell'app). Partono solo se c'è la variabile
/// DDL_TEST_SFTP = "host;porta;utente;password;cartella del PC che il server mostra come radice",
/// ad esempio con un server di prova locale. Non usare un server con file veri: i test scrivono nella radice.
/// </summary>
public class RealSftpTests
{
    private static readonly string[]? Cfg = Environment.GetEnvironmentVariable("DDL_TEST_SFTP")?.Split(';');

    public sealed class SftpFactAttribute : FactAttribute
    {
        public SftpFactAttribute()
        {
            if (Cfg is not { Length: 5 }) Skip = "DDL_TEST_SFTP non impostata";
            else if (Media.Ffmpeg == null) Skip = "ffmpeg/ffprobe non trovati";
        }
    }

    private static SftpConfig Server => new() { Name = "Test", Host = Cfg![0], Port = int.Parse(Cfg[1]), Username = Cfg[2], Password = Cfg[3] };
    private static string Root => Cfg![4];

    private static string NewFolder()
    {
        var name = "t" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(Path.Combine(Root, name));
        return name;
    }

    private static string MakeOn(string folder, string name, params string[] encode) =>
        Media.Make(Path.Combine(Root, folder), name, Media.Sources(2, audioTracks: 2).Concat(new[]
        {
            "-map", "0:v", "-map", "1:a", "-map", "2:a",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=ita"
        }).Concat(encode).ToArray());

    [SftpFact]
    public async Task SshNet_ReplaceMkv_WithWebMp4()
    {
        var folder = NewFolder();
        MakeOn(folder, "Ep 01.mkv", "-c:v", "mpeg4", "-c:a", "ac3");
        using var work = new TempDir();
        using var client = await SshNetConnector.ConnectAsync(Server);
        var progress = new List<ConvertStage>();

        var r = await Media.Converter().ConvertRemoteAsync(new SshNetRemoteFiles(client), $"/{folder}/Ep 01.mkv",
            new ConvertOptions(ConvertPreset.WebAuto, ReplaceOriginal: true), work.Path, p => { lock (progress) progress.Add(p.Stage); }, default);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal($"/{folder}/Ep 01.mp4", Assert.Single(r.Outputs));
        var files = Directory.GetFiles(Path.Combine(Root, folder)).Select(Path.GetFileName).ToList();
        Assert.Equal(new[] { "Ep 01.mp4" }, files);
        var p = await Media.ProbeAsync(Path.Combine(Root, folder, "Ep 01.mp4"));
        Assert.Equal(WebStreamLevel.Ok, WebStreamRules.Evaluate(p).Level);
        Assert.Equal("ita", p.First(s => s.Type == "audio").Language);
        Assert.Contains(ConvertStage.Downloading, progress);
        Assert.Contains(ConvertStage.Uploading, progress);
        Assert.Empty(Directory.GetFileSystemEntries(work.Path));
    }

    [SftpFact]
    public async Task SshNet_SameNameReplace_AndSkipWithoutDownload()
    {
        var folder = NewFolder();
        MakeOn(folder, "f.mp4", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "ac3");
        using var work = new TempDir();
        using var client = await SshNetConnector.ConnectAsync(Server);
        var fs = new SshNetRemoteFiles(client);

        var r = await Media.Converter().ConvertRemoteAsync(fs, $"/{folder}/f.mp4", new ConvertOptions(ConvertPreset.WebAuto, ReplaceOriginal: true), work.Path, _ => { }, default);
        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal(new[] { "f.mp4" }, Directory.GetFiles(Path.Combine(Root, folder)).Select(Path.GetFileName));

        // Ora è compatibile: la seconda volta si salta, senza scaricare
        var stages = new List<ConvertStage>();
        var again = await Media.Converter().ConvertRemoteAsync(fs, $"/{folder}/f.mp4", new ConvertOptions(ConvertPreset.WebAuto, ReplaceOriginal: true), work.Path, p => stages.Add(p.Stage), default);
        Assert.Equal(ConvertOutcomeKind.Skipped, again.Kind);
        Assert.DoesNotContain(ConvertStage.Downloading, stages);
    }

    [SftpFact]
    public async Task Queue_RemoteFolder_IsExpandedAndConverted()
    {
        var folder = NewFolder();
        Directory.CreateDirectory(Path.Combine(Root, folder, "S1"));
        MakeOn(Path.Combine(folder, "S1"), "a.mkv", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "ac3");
        MakeOn(folder, "b.avi", "-c:v", "mpeg4", "-c:a", "libmp3lame");
        File.WriteAllText(Path.Combine(Root, folder, "readme.txt"), "x");

        var settings = new AppSettings { ConvertPreset = ConvertPreset.WebAuto, ConvertIncludeSubfolders = true };
        var vm = new ConvertTabViewModel(new FfmpegLocator(NullLogger<FfmpegLocator>.Instance), settings, () => { },
            new SftpSessionLimiter(), new SharedState(), NullLogger.Instance);

        await vm.AddRemoteAsync(Server, new[] { new RemoteConvertItem("/" + folder, true, 0) });
        Assert.Equal(2, vm.Jobs.Count);
        Assert.Contains("1 file non video ignorato", vm.StatusMessage);
        vm.StartAllCommand.Execute(null);

        var until = DateTime.UtcNow.AddSeconds(120);
        while (vm.Jobs.Any(j => j.CanStop) && DateTime.UtcNow < until) await Task.Delay(100);

        Assert.All(vm.Jobs, j => Assert.Equal(ConvertJobStatus.Done, j.Status));
        Assert.True(File.Exists(Path.Combine(Root, folder, "S1", "a.web.mp4")));   // nome proposto con «Tieni l'originale»
        Assert.True(File.Exists(Path.Combine(Root, folder, "b.web.mp4")));
        Assert.True(File.Exists(Path.Combine(Root, folder, "b.avi")));   // "Tieni l'originale"
    }

    [SftpFact]
    public async Task SshNet_PauseStopsTheDownload_ResumeFinishes()
    {
        var folder = NewFolder();
        var big = Path.Combine(Root, folder, "big.bin");
        File.WriteAllBytes(big, new byte[40 * 1024 * 1024]);
        using var work = new TempDir();
        using var client = await SshNetConnector.ConnectAsync(Server);
        var gate = new PauseGate();
        gate.Pause();
        var fs = new SshNetRemoteFiles(client, gate);
        long got = 0;

        var task = fs.DownloadAsync($"/{folder}/big.bin", work["big.bin"], n => Interlocked.Exchange(ref got, n), default);
        await Task.Delay(1500);
        Assert.False(task.IsCompleted);
        Assert.Equal(0, Interlocked.Read(ref got));

        gate.Resume();
        await task;
        Assert.Equal(new FileInfo(big).Length, new FileInfo(work["big.bin"]).Length);
    }

    [SftpFact]
    public async Task SshNet_Embed_UsesSubtitleNextToTheVideoOnTheServer()
    {
        var folder = NewFolder();
        MakeOn(folder, "Ep.mkv", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac");
        File.WriteAllText(Path.Combine(Root, folder, "Ep.ita.srt"), "1\n00:00:00,000 --> 00:00:01,000\nCiao\n\n");
        using var work = new TempDir();
        using var client = await SshNetConnector.ConnectAsync(Server);

        var r = await Media.Converter().ConvertRemoteAsync(new SshNetRemoteFiles(client), $"/{folder}/Ep.mkv",
            new ConvertOptions(ConvertPreset.EmbedSubtitles, OutputStem: "Ep con sub"), work.Path, _ => { }, default);

        Assert.Equal(ConvertOutcomeKind.Done, r.Kind);
        Assert.Equal($"/{folder}/Ep con sub.mkv", r.Outputs[0]);
        var subs = (await Media.ProbeAsync(Path.Combine(Root, folder, "Ep con sub.mkv"))).Where(x => x.Type == "subtitle").ToList();
        Assert.Equal("ita", Assert.Single(subs).Language);
    }
}
