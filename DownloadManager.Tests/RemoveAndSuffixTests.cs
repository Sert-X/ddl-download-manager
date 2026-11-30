using DownloadManager.Models;
using DownloadManager.Services.Conversion;
using DownloadManager.Services.Download;
using DownloadManager.Services.Sftp;
using DownloadManager.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DownloadManager.Tests;

/// <summary>Rimozione dei file in coda (singola e totale) e suffisso del nome modificabile.</summary>
public class RemoveAndSuffixTests
{
    private static (ConvertTabViewModel Vm, AppSettings Settings) NewVm(ConvertPreset preset = ConvertPreset.WebAuto, AppSettings? settings = null)
    {
        settings ??= new AppSettings { ConvertPreset = preset };
        var vm = new ConvertTabViewModel(new FfmpegLocator(NullLogger<FfmpegLocator>.Instance), settings, () => { },
            new SftpSessionLimiter(), new SharedState(), NullLogger.Instance);
        return (vm, settings);
    }

    private static async Task WaitAsync(Func<bool> cond, int seconds = 60)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!cond())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            await Task.Delay(50);
        }
    }

    private static string Small(TempDir dir, string name) =>
        Media.Make(dir.Path, name, Media.Sources(1).Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());

    private static string Long(TempDir dir, string name) =>
        Media.Make(dir.Path, name, Media.Sources(20, size: "1280x720").Concat(new[] { "-c:v", "mpeg4", "-c:a", "ac3" }).ToArray());

    // ---------------- Rimozione

    [FfmpegFact]
    public async Task QueuedFile_CanBeRemoved_AndNeverRuns()
    {
        using var dir = new TempDir();
        var (vm, _) = NewVm(ConvertPreset.WebH264);
        await vm.AddLocalAsync(new[] { Long(dir, "a.mkv"), Small(dir, "b.mkv") });
        var (a, b) = (vm.Jobs[0], vm.Jobs[1]);
        vm.Start(new[] { a, b });
        await WaitAsync(() => a.Status == ConvertJobStatus.Running);
        Assert.Equal(ConvertJobStatus.Queued, b.Status);
        Assert.True(b.CanRemove);

        Assert.Equal(0, vm.Remove(new[] { b }));
        Assert.DoesNotContain(b, vm.Jobs);

        vm.Stop(new[] { a });
        await WaitAsync(() => a.Status == ConvertJobStatus.Stopped);
        await Task.Delay(1000);
        Assert.False(File.Exists(dir["b.web.mp4"]));                 // tolto dalla coda: non è partito
    }

    [FfmpegFact]
    public async Task RemoveWaiting_KeepsRunningAndFinished()
    {
        using var dir = new TempDir();
        var (vm, _) = NewVm(ConvertPreset.WebH264);
        await vm.AddLocalAsync(new[] { Long(dir, "a.mkv"), Small(dir, "b.mkv"), Small(dir, "c.mkv"), Small(dir, "d.mkv") });
        var (a, b, c, d) = (vm.Jobs[0], vm.Jobs[1], vm.Jobs[2], vm.Jobs[3]);
        vm.Force(new[] { d });
        await WaitAsync(() => d.IsDone);                               // finito
        vm.Start(new[] { a, b });                                      // a in corso, b in coda, c pronto
        await WaitAsync(() => a.Status == ConvertJobStatus.Running);

        vm.RemoveWaitingCommand.Execute(null);

        Assert.Equal(new[] { a, d }, vm.Jobs);
        Assert.Contains("2 file", vm.StatusMessage);
        vm.StopAllCommand.Execute(null);
        await WaitAsync(() => !a.IsActive);
    }

    [FfmpegFact]
    public async Task RemoveAll_LeavesOnlyActive()
    {
        using var dir = new TempDir();
        var (vm, _) = NewVm(ConvertPreset.WebH264);
        await vm.AddLocalAsync(new[] { Long(dir, "a.mkv"), Small(dir, "b.mkv"), Small(dir, "c.mkv") });
        var a = vm.Jobs[0];
        vm.Start(new[] { a, vm.Jobs[1] });
        await WaitAsync(() => a.Status == ConvertJobStatus.Running);
        vm.Pause(new[] { a });

        vm.RemoveAllCommand.Execute(null);

        Assert.Equal(new[] { a }, vm.Jobs);                           // in pausa: resta
        Assert.Contains("1 file in corso o in pausa", vm.StatusMessage);
        vm.Stop(new[] { a });
        await WaitAsync(() => !a.IsActive);
        vm.RemoveAllCommand.Execute(null);
        Assert.Empty(vm.Jobs);
        Assert.Equal("✅ Lista svuotata.", vm.StatusMessage);
    }

    // ---------------- Suffisso

    [Theory]
    [InlineData(".web", true)]
    [InlineData(" - versione web", true)]
    [InlineData("_HD", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(".a/b", false)]
    [InlineData("x?", false)]
    [InlineData(".web.", false)]
    public void ValidateSuffix(string suffix, bool ok) => Assert.Equal(ok, OutputNaming.ValidateSuffix(suffix) == null);

    [Fact]
    public void SuggestStem_UsesCustomSuffix()
    {
        Assert.Equal("Film - web", OutputNaming.SuggestStem(@"C:\v\Film.mkv", new ConvertOptions(ConvertPreset.WebAuto, NameSuffix: " - web")));
        Assert.Equal("Film", OutputNaming.SuggestStem(@"C:\v\Film.mkv", new ConvertOptions(ConvertPreset.WebAuto, ReplaceOriginal: true, NameSuffix: " - web")));
        Assert.Equal("Film.web", OutputNaming.SuggestStem(@"C:\v\Film.mkv", new ConvertOptions(ConvertPreset.WebAuto, NameSuffix: "")));
    }

    [FfmpegFact]
    public async Task Suffix_UpdatesProposedNames_NotHandWrittenOnes_AndIsSavedPerPreset()
    {
        using var dir = new TempDir();
        var (vm, settings) = NewVm();
        Assert.Equal(".web", vm.NameSuffix);
        Assert.True(vm.IsDefaultSuffix);
        await vm.AddLocalAsync(new[] { Small(dir, "a.mkv"), Small(dir, "b.mkv") });
        var (a, b) = (vm.Jobs[0], vm.Jobs[1]);
        b.OutputStem = "Il mio nome";

        vm.NameSuffix = " [web]";

        Assert.Equal("a [web]", a.OutputStem);
        Assert.Equal("Il mio nome", b.OutputStem);
        Assert.Equal(" [web]", settings.ConvertSuffixes["WebAuto"]);
        Assert.False(vm.IsDefaultSuffix);

        // Non valido: segnalato, non applicato né salvato
        vm.NameSuffix = "x?";
        Assert.True(vm.HasSuffixError);
        Assert.Equal("a [web]", a.OutputStem);
        Assert.Equal(" [web]", settings.ConvertSuffixes["WebAuto"]);

        // Ogni profilo ha il suo; tornando indietro si ritrova quello salvato
        vm.SelectedPreset = ConvertPresetOption.For(ConvertPreset.HevcSmall);
        Assert.Equal(".hevc", vm.NameSuffix);
        Assert.False(vm.HasSuffixError);
        vm.SelectedPreset = ConvertPresetOption.For(ConvertPreset.WebAuto);
        Assert.Equal(" [web]", vm.NameSuffix);

        // I nuovi file usano il suffisso; "Predefinito" lo riporta a ".web"
        await vm.AddLocalAsync(new[] { Small(dir, "c.mkv") });
        Assert.Equal("c [web]", vm.Jobs[2].OutputStem);
        vm.ResetSuffixCommand.Execute(null);
        Assert.Equal(".web", vm.NameSuffix);
        Assert.False(settings.ConvertSuffixes.ContainsKey("WebAuto"));
        Assert.Equal("c.web", vm.Jobs[2].OutputStem);

        // La conversione usa davvero il nome
        vm.Start(new[] { vm.Jobs[2] });
        await WaitAsync(() => vm.Jobs[2].IsFinished);
        Assert.Equal(dir["c.web.mp4"], Assert.Single(vm.Jobs[2].Outputs));
    }

    [Fact]
    public void SavedSuffix_IsLoadedAtStart()
    {
        var settings = new AppSettings { ConvertPreset = ConvertPreset.Web720 };
        settings.ConvertSuffixes["Web720"] = "_mobile";
        var (vm, _) = NewVm(settings: settings);
        Assert.Equal("_mobile", vm.NameSuffix);
        Assert.True(vm.ShowSuffix);
        vm.SelectedPreset = ConvertPresetOption.For(ConvertPreset.ExtractAudio);
        Assert.False(vm.ShowSuffix);                                  // estrazioni: nessun suffisso
    }

    // ---------------- Pausa tutti

    [FfmpegFact]
    public async Task PauseAll_EnabledOnlyWithSomethingToPause()
    {
        using var dir = new TempDir();
        var (vm, _) = NewVm(ConvertPreset.WebH264);
        Assert.False(vm.CanTogglePauseAll);                            // lista vuota

        await vm.AddLocalAsync(new[] { Long(dir, "a.mkv"), Small(dir, "b.mkv") });
        Assert.False(vm.CanTogglePauseAll);                            // solo file "Pronti"

        var (a, b) = (vm.Jobs[0], vm.Jobs[1]);
        vm.Start(new[] { a });
        await WaitAsync(() => a.Status == ConvertJobStatus.Running);
        Assert.True(vm.CanTogglePauseAll);

        vm.TogglePauseAllCommand.Execute(null);
        Assert.True(vm.IsPaused);
        Assert.True(vm.CanTogglePauseAll);                             // si deve poter riprendere
        Assert.Equal("Riprendi tutti", vm.PauseAllText);

        // Fermato e tolto tutto: la pausa generale si spegne da sola
        vm.Stop(new[] { a });
        await WaitAsync(() => a.Status == ConvertJobStatus.Stopped);
        Assert.False(vm.IsPaused);
        Assert.False(vm.CanTogglePauseAll);
        vm.RemoveAllCommand.Execute(null);
        Assert.False(vm.CanTogglePauseAll);
    }

    [FfmpegFact]
    public async Task AfterPauseAllAndEmptyQueue_RowStartStillRuns()
    {
        using var dir = new TempDir();
        var (vm, _) = NewVm(ConvertPreset.WebH264);
        await vm.AddLocalAsync(new[] { Long(dir, "a.mkv"), Small(dir, "b.mkv") });
        var (a, b) = (vm.Jobs[0], vm.Jobs[1]);
        vm.Start(new[] { a });
        await WaitAsync(() => a.Status == ConvertJobStatus.Running);
        vm.TogglePauseAllCommand.Execute(null);
        vm.Stop(new[] { a });
        await WaitAsync(() => a.Status == ConvertJobStatus.Stopped);

        vm.Start(new[] { b });                                         // ▶ sulla riga
        await WaitAsync(() => b.IsFinished);
        Assert.Equal(ConvertJobStatus.Done, b.Status);
    }
}
