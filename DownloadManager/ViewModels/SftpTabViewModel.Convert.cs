using DownloadManager.Models;

namespace DownloadManager.ViewModels;

/// <summary>Quello che serve alla tab "Converti" per i file scelti nel browser SFTP.</summary>
public partial class SftpTabViewModel
{
    /// <summary>Server del pannello di destra (false) o di sinistra (true), null se non connesso.</summary>
    public SftpConfig? ServerOfPanel(bool left) => left
        ? (IsServer2Connected ? _server2Config : null)
        : (IsRemoteConnected ? RemoteConfig : null);

    /// <summary>Rilegge la cartella del PC aperta (dopo una conversione di file del PC).</summary>
    public async void RefreshLocalSoon()
    {
        try { await SftpRefreshLocalInternalAsync(silent: true); } catch { /* solo un aggiornamento della vista */ }
    }
}
