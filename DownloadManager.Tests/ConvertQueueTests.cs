using DownloadManager.Models;
using DownloadManager.Services.Download;
using DownloadManager.Services.Sftp;
using DownloadManager.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DownloadManager.Tests;

/// <summary>Coda della tab "Converti" (ViewModel), con impostazioni finte: le impostazioni vere non vengono toccate.</summary>
public class ConvertQueueTests
{
    private static (ConvertTabViewModel Vm, AppSettings Settings, Func<int> Saves) NewVm(ConvertPreset preset = ConvertPreset.WebAuto)
    {
        var settings = new AppSettings { ConvertPreset = preset, ConvertIncludeSubfolders = true };
        int saves = 0;
        var vm = new ConvertTabViewModel(new FfmpegLocator(NullLogger<FfmpegLocator>.Instance), settings, () => saves++,
            new SftpSessionLimiter(), new SharedState(), NullLogger.Instance);
        return (vm, settings, () => saves);
    }

    private static async Task WaitFinishedAsync(ConvertTabViewModel vm, int seconds = 120)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (vm.Jobs.Any(j => j.Status is ConvertJobStatus.Queued or ConvertJobStatus.Running or ConvertJobStatus.Paused))
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("la coda non è finita: " + string.Join(", ", vm.Jobs.Select(j => $"{j.FileName}={j.Status}")));
            await Task.Delay(100);
        }
    }

    [FfmpegFact]
    public async Task Folder_IsExpandedRecursively_NonVideosIgnored_AndConverted()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir["Stagione 1"]);
        string[] enc = { "-c:v", "mpeg4", "-c:a", "ac3" };
        Media.Make(dir["Stagione 1"], "Ep 2.mkv", Media.Sources(1).Concat(enc).ToArray());
        Media.Make(dir["Stagione 1"], "Ep 10.mkv", Media.Sources(1).Concat(enc).ToArray());
        Media.Make(dir.Path, "ok.mp4", Media.Sources(1).Concat(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart" }).ToArray());
        File.WriteAllText(dir["note.txt"], "x");
        var (vm, _, _) = NewVm();

        await vm.AddLocalAsync(new[] { dir.Path });

        Assert.Equal(3, vm.Jobs.Count);
        Assert.Contains("1 file non video ignorato", vm.StatusMessage);
        await Task.Delay(500);
        Assert.All(vm.Jobs, j => Assert.Equal(ConvertJobStatus.Ready, j.Status));   // non partono da soli
        vm.StartAllCommand.Execute(null);
        await WaitFinishedAsync(vm);

        Assert.Equal(ConvertJobStatus.Skipped, vm.Jobs.Single(j => j.FileName == "ok.mp4").Status);
        foreach (var ep in vm.Jobs.Where(j => j.FileName.StartsWith("Ep")))
        {
            Assert.Equal(ConvertJobStatus.Done, ep.Status);
            Assert.True(File.Exists(Assert.Single(ep.Outputs)));
            Assert.True(File.Exists(ep.SourcePath));   // "Tieni l'originale" è la scelta iniziale
        }
        Assert.Contains("completati", vm.QueueStats);
        Assert.False(vm.IsBusy);
    }

    [FfmpegFact]
    public async Task SameFileTwice_IsNotQueuedTwice()
    {
        using var dir = new TempDir();
        var f = Media.Make(dir.Path, "a.mkv", Media.Sources(1).Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());
        var (vm, _, _) = NewVm();

        await vm.AddLocalAsync(new[] { f });
        await vm.AddLocalAsync(new[] { f });

        Assert.Single(vm.Jobs);
        Assert.Contains("già in lista", vm.StatusMessage);
        Assert.Equal(ConvertJobStatus.Ready, vm.Jobs[0].Status);
    }

    [FfmpegFact]
    public async Task OptionsAreFrozenWhenQueued()
    {
        using var dir = new TempDir();
        var f = Media.Make(dir.Path, "a.mkv", Media.Sources(1).Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());
        var (vm, settings, saves) = NewVm();
        await vm.AddLocalAsync(new[] { f });

        vm.SelectedPreset = ConvertPresetOption.For(ConvertPreset.ExtractAudio);
        vm.ReplaceOriginal = true;

        Assert.Equal(ConvertPreset.WebAuto, vm.Jobs[0].Options.Preset);
        Assert.False(vm.Jobs[0].Options.ReplaceOriginal);
        Assert.Equal(ConvertPreset.ExtractAudio, settings.ConvertPreset);   // la scelta resta salvata
        Assert.True(settings.ConvertReplaceOriginal);
        Assert.True(saves() >= 2);
        Assert.False(vm.ShowReplace);                                   // l'MP3 non sostituisce mai
        Assert.False(vm.ShowEncoder);
    }

    [FfmpegFact]
    public async Task Cancel_Running_ThenRetry_Succeeds()
    {
        using var dir = new TempDir();
        var f = Media.Make(dir.Path, "long.mkv", Media.Sources(30, size: "1280x720").Concat(new[] { "-c:v", "mpeg4", "-q:v", "5", "-c:a", "ac3" }).ToArray());
        var hash = Media.Hash(f);
        var (vm, _, _) = NewVm(ConvertPreset.WebH264);

        await vm.AddLocalAsync(new[] { f });
        var job = vm.Jobs[0];
        vm.Start(new[] { job });
        var until = DateTime.UtcNow.AddSeconds(30);
        while (job.Status != ConvertJobStatus.Running && DateTime.UtcNow < until) await Task.Delay(50);
        await Task.Delay(1500);   // ffmpeg al lavoro
        vm.Stop(new[] { job });
        await WaitFinishedAsync(vm);

        Assert.Equal(ConvertJobStatus.Stopped, job.Status);
        Assert.Equal(hash, Media.Hash(f));
        await Task.Delay(300);
        Assert.Equal(new[] { f }, Directory.GetFiles(dir.Path));
        Assert.Equal(0, vm.Remove(new[] { job }));
        Assert.Empty(vm.Jobs);
    }

    [FfmpegFact]
    public async Task RunningJob_CannotBeRemoved()
    {
        using var dir = new TempDir();
        var f = Media.Make(dir.Path, "long.mkv", Media.Sources(20, size: "1280x720").Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());
        var (vm, _, _) = NewVm(ConvertPreset.WebH264);
        await vm.AddLocalAsync(new[] { f });
        var job = vm.Jobs[0];
        vm.Start(new[] { job });
        var until = DateTime.UtcNow.AddSeconds(30);
        while (job.Status != ConvertJobStatus.Running && DateTime.UtcNow < until) await Task.Delay(50);

        Assert.Equal(1, vm.Remove(new[] { job }));
        Assert.Single(vm.Jobs);
        vm.StopAllCommand.Execute(null);
        await WaitFinishedAsync(vm);
    }

    [Fact]
    public void ProfilesWithoutReplace_HideTheChoice()
    {
        var (vm, _, _) = NewVm();
        Assert.True(vm.ShowReplace && vm.ShowEncoder && vm.ShowHevcChoice);
        vm.SelectedPreset = ConvertPresetOption.For(ConvertPreset.Web720);
        Assert.False(vm.ShowReplace);
        Assert.True(vm.ShowEncoder);
        Assert.False(vm.ShowHevcChoice);
    }
}
