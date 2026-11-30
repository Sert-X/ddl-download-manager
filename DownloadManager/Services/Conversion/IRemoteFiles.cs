using DownloadManager.Services.Sftp;
using Renci.SshNet;

namespace DownloadManager.Services.Conversion;

/// <summary>Operazioni sui file del server che servono alla conversione (separate per poterle provare nei test).</summary>
public interface IRemoteFiles
{
    long GetSize(string path);
    bool Exists(string path);
    /// <summary>Nomi dei file (non cartelle) di una cartella.</summary>
    IReadOnlyList<string> ListFileNames(string folder);
    Task DownloadAsync(string remotePath, string localPath, Action<long> onBytes, CancellationToken ct);
    /// <summary>Carica il file; se <paramref name="remotePath"/> esiste viene sovrascritto.</summary>
    Task UploadAsync(string localPath, string remotePath, Action<long> onBytes, CancellationToken ct);
    /// <summary>Rinomina; fallisce se la destinazione esiste.</summary>
    void Rename(string from, string to);
    void Delete(string path);
    /// <summary>Tracce lette dall'inizio del file (pochi MB, senza scaricarlo); null se non si riesce.</summary>
    Task<IReadOnlyList<ProbedStream>?> ProbeHeadAsync(string ffprobe, string remotePath, long size, CancellationToken ct);
    Task<MediaLayout> LayoutAsync(string remotePath, CancellationToken ct);
}

/// <summary>File del server con una connessione SSH.NET propria (non quella del browser SFTP).</summary>
/// <param name="gate">Pausa: i trasferimenti si fermano tra un blocco e l'altro.</param>
public sealed class SshNetRemoteFiles(SftpClient client, PauseGate? gate = null) : IRemoteFiles
{
    public long GetSize(string path) => client.GetAttributes(path).Size;
    public bool Exists(string path) => client.Exists(path);
    public void Rename(string from, string to) => client.RenameFile(from, to);
    public void Delete(string path) => client.DeleteFile(path);

    public IReadOnlyList<string> ListFileNames(string folder) =>
        client.ListDirectory(string.IsNullOrEmpty(folder) ? "/" : folder).Where(f => f.IsRegularFile).Select(f => f.Name).ToList();

    public Task DownloadAsync(string remotePath, string localPath, Action<long> onBytes, CancellationToken ct) => Task.Run(() =>
    {
        using var file = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        using var guarded = new CancellableStream(file, ct, gate);
        client.DownloadFile(remotePath, guarded, n => onBytes((long)n));
        ct.ThrowIfCancellationRequested();
    }, ct);

    public Task UploadAsync(string localPath, string remotePath, Action<long> onBytes, CancellationToken ct) => Task.Run(() =>
    {
        using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var guarded = new CancellableStream(file, ct, gate);
        client.UploadFile(guarded, remotePath, true, n => onBytes((long)n));
        ct.ThrowIfCancellationRequested();
    }, ct);

    public async Task<IReadOnlyList<ProbedStream>?> ProbeHeadAsync(string ffprobe, string remotePath, long size, CancellationToken ct)
    {
        try { return await WebStreamCheckerService.ProbeRemoteStreamsAsync(client, ffprobe, remotePath, size, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    public async Task<MediaLayout> LayoutAsync(string remotePath, CancellationToken ct)
    {
        try
        {
            return await Task.Run(async () =>
            {
                using var stream = client.OpenRead(remotePath);
                return await MediaLayout.InspectAsync(stream, ct);
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return MediaLayout.Unknown; }
    }
}

/// <summary>Stream che interrompe letture e scritture quando si annulla e le ferma in pausa (le copie SSH.NET sono bloccanti).</summary>
internal sealed class CancellableStream(Stream inner, CancellationToken ct, PauseGate? gate = null) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) { Check(); return inner.Read(buffer, offset, count); }
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);
    public override void Write(byte[] buffer, int offset, int count) { Check(); inner.Write(buffer, offset, count); }

    private void Check()
    {
        ct.ThrowIfCancellationRequested();
        gate?.Wait(ct);
    }
}
