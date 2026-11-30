using System.Diagnostics;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DownloadManager.Models;
using DownloadManager.Services.Conversion;
using DownloadManager.Services.Sftp;
using DownloadManager.ViewModels;

namespace DownloadManager.Views;

/// <summary>Tab "Converti" e voce "Converti..." nei menu del browser SFTP.</summary>
public partial class MainWindow
{
    /// <summary>Indice della tab "Converti" nella barra principale.</summary>
    private const int ConvertTabIndex = 8;

    private static readonly FilePickerFileType VideoFiles = new("Video")
    {
        Patterns = WebStreamCheckerService.VideoExtensions.Select(e => "*" + e).ToArray()
    };

    private static readonly FilePickerFileType SubtitleFiles = new("Sottotitoli")
    {
        Patterns = SubtitleSidecars.Extensions.Select(e => "*" + e).ToArray()
    };

    private async void OnConvertAddFilesClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Video da convertire",
            AllowMultiple = true,
            FileTypeFilter = new[] { VideoFiles, FilePickerFileTypes.All }
        });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count > 0) await Vm.Conversion.AddLocalAsync(paths);
    }

    private async void OnConvertAddFolderClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var folder = await RemoteFolderPickerDialog.ShowLocalAsync(this, null, "Cartella da convertire");
        if (!string.IsNullOrEmpty(folder)) await Vm.Conversion.AddLocalAsync(new[] { folder });
    }

    /// <summary>Server scelto nella tab, se connesso (altrimenti un messaggio).</summary>
    private RemoteServerTab? ConnectedConvertServer()
    {
        var conv = Vm!.Conversion;
        var tab = conv.SelectedServer;
        if (tab != null && tab.Service.IsConnected) return tab;
        conv.StatusMessage = "⚠ Il server non è connesso: aprilo nella tab SFTP.";
        return null;
    }

    private string StartFolderOf(RemoteServerTab tab) => tab.IsMain ? Vm!.Sftp.MainRemotePath : tab.Path;

    private async void OnConvertAddRemoteFilesClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null || ConnectedConvertServer() is not { } tab) return;
        var files = await RemoteFolderPickerDialog.ShowFilesAsync(this, tab.Service, StartFolderOf(tab), $"Video da convertire su {tab.Name}",
            name => WebStreamCheckerService.VideoExtensions.Contains(Path.GetExtension(name)));
        if (files.Count == 0) return;
        await Vm.Conversion.AddRemoteAsync(tab.Config, files.Select(f => new RemoteConvertItem(f.FullPath, false, f.Size)).ToList());
    }

    private async void OnConvertAddRemoteClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null || ConnectedConvertServer() is not { } tab) return;
        var folder = await RemoteFolderPickerDialog.ShowAsync(this, tab.Service, StartFolderOf(tab), $"Cartella da convertire su {tab.Name}");
        if (string.IsNullOrEmpty(folder)) return;
        await Vm.Conversion.AddRemoteAsync(tab.Config, new[] { new RemoteConvertItem(folder, true, 0) });
    }

    // ───── Righe della lista ─────

    private void OnConvertJobStartClick(object? sender, RoutedEventArgs e) => Vm?.Conversion.Start(QueueTargets<ConvertJob>(sender));
    private void OnConvertJobForceClick(object? sender, RoutedEventArgs e) => Vm?.Conversion.Force(QueueTargets<ConvertJob>(sender));
    private void OnConvertJobPauseClick(object? sender, RoutedEventArgs e) => Vm?.Conversion.Pause(QueueTargets<ConvertJob>(sender));
    private void OnConvertJobResumeClick(object? sender, RoutedEventArgs e) => Vm?.Conversion.Resume(QueueTargets<ConvertJob>(sender));
    private void OnConvertJobStopClick(object? sender, RoutedEventArgs e) => Vm?.Conversion.Stop(QueueTargets<ConvertJob>(sender));

    private async void OnConvertJobRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        int blocked = Vm.Conversion.Remove(QueueTargets<ConvertJob>(sender));
        if (blocked > 0)
            await InfoDialog.ShowAsync(this,
                blocked == 1
                    ? "Una conversione è ancora in corso o in pausa e non è stata rimossa. Fermala prima, poi rimuovila dalla lista."
                    : $"{blocked} conversioni sono ancora in corso o in pausa e non sono state rimosse. Fermale prima, poi rimuovile dalla lista.",
                "Rimozione non possibile");
    }

    private async void OnConvertJobPickSubtitleClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null || ResolveItem<ConvertJob>(sender) is not { } job) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Sottotitolo per «{job.FileName}»",
            AllowMultiple = false,
            FileTypeFilter = new[] { SubtitleFiles }
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) Vm.Conversion.AddSubtitleFile(job, path);
    }

    private void OnConvertJobOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        var job = QueueTargets<ConvertJob>(sender).FirstOrDefault();
        if (job == null || job.IsRemote) return;
        var file = job.Outputs.FirstOrDefault(File.Exists) ?? (File.Exists(job.SourcePath) ? job.SourcePath : null);
        try
        {
            if (file != null) Process.Start("explorer.exe", $"/select,\"{file}\"");
            else if (Directory.Exists(job.Folder)) Process.Start("explorer.exe", $"\"{job.Folder}\"");
        }
        catch { /* Esplora risorse non disponibile */ }
    }

    // ───── Browser SFTP: clic destro → "Converti..." ─────

    private async void OnLocalConvertClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var targets = ResolveItems<LocalFileEntry>(sender);
        if (targets.Count == 0) return;
        MainTabs.SelectedIndex = ConvertTabIndex;
        await Vm.Conversion.AddLocalAsync(targets.Select(t => t.FullPath));
    }

    private void OnRemoteConvertClick(object? sender, RoutedEventArgs e) => _ = RemoteConvertAsync(sender, left: false);
    private void OnServer2ConvertClick(object? sender, RoutedEventArgs e) => _ = RemoteConvertAsync(sender, left: true);

    private async Task RemoteConvertAsync(object? sender, bool left)
    {
        if (Vm == null) return;
        var targets = ResolveItems<SftpRemoteEntry>(sender);
        if (targets.Count == 0) return;
        var server = Vm.Sftp.ServerOfPanel(left);
        if (server == null)
        {
            Vm.Sftp.SftpStatusMessage = "Il server non è connesso.";
            return;
        }
        MainTabs.SelectedIndex = ConvertTabIndex;
        await Vm.Conversion.AddRemoteAsync(server, targets.Select(t => new RemoteConvertItem(t.FullPath, t.IsDirectory, t.Size)).ToList());
    }
}
