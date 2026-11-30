using System.Diagnostics;
using DownloadManager.Services.Conversion;
using DownloadManager.Services.Sftp;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DownloadManager.Tests;

/// <summary>Trova ffmpeg e crea video di prova sintetici (pochi secondi, piccoli).</summary>
public static class Media
{
    public static readonly string? Ffmpeg = Locate();
    public static string Ffprobe => Path.Combine(Path.GetDirectoryName(Ffmpeg!)!, "ffprobe.exe");

    private static string? Locate()
    {
        var candidates = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DDLDownloadManager", "ffmpeg", "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe"),
        };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir.Trim(), "ffmpeg.exe"));
        return candidates.FirstOrDefault(p => File.Exists(p) && File.Exists(Path.Combine(Path.GetDirectoryName(p)!, "ffprobe.exe")));
    }

    public static MediaConverter Converter() => new(Ffmpeg!, NullLogger.Instance) { DeleteLocal = File.Delete };

    /// <summary>Esegue ffmpeg con gli argomenti dati (l'ultimo è il file di uscita).</summary>
    public static string Make(string dir, string name, params string[] args)
    {
        var output = Path.Combine(dir, name);
        var all = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error" };
        all.AddRange(args);
        all.Add(output);
        var (code, err) = Run(Ffmpeg!, all);
        if (code != 0) throw new InvalidOperationException($"ffmpeg non ha creato {name}: {err}");
        return output;
    }

    /// <summary>Sorgenti lavfi: video di prova e tono, <paramref name="seconds"/> secondi.</summary>
    public static string[] Sources(int seconds = 3, string size = "320x240", int audioTracks = 1) =>
        new[] { "-f", "lavfi", "-i", $"testsrc2=size={size}:rate=25:duration={seconds}" }
            .Concat(Enumerable.Range(0, audioTracks).SelectMany(i => new[] { "-f", "lavfi", "-i", $"sine=frequency={440 + 110 * i}:duration={seconds}" }))
            .ToArray();

    public static async Task<ProbeOutput> ProbeAsync(string file) =>
        (ProbeOutput)await WebStreamCheckerService.ProbeLocalStreamsAsync(Ffprobe, file, CancellationToken.None);

    /// <summary>Larghezza e altezza del video.</summary>
    public static (int W, int H) Size(string file)
    {
        var (_, output) = Run(Ffprobe, new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0", file }, stdout: true);
        var p = output.Trim().Split(',');
        return (int.Parse(p[0]), int.Parse(p[1]));
    }

    public static (int Code, string Output) Run(string exe, IEnumerable<string> args, bool stdout = false)
    {
        var psi = new ProcessStartInfo { FileName = exe, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, stdout ? o.Result : e.Result);
    }

    public static string Hash(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s));
    }
}

/// <summary>Cartella temporanea per un test, cancellata alla fine.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ddl-convert-tests", Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string this[string name] => System.IO.Path.Combine(Path, name);
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

/// <summary>Salta il test se ffmpeg/ffprobe non ci sono.</summary>
public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute() { if (Media.Ffmpeg == null) Skip = "ffmpeg/ffprobe non trovati"; }
}

/// <summary>
/// "Server" finto per i test: i percorsi remoti ("/cartella/file") sono file di una cartella del PC.
/// Conta i download per verificare che i file già a posto non vengano scaricati.
/// </summary>
public sealed class FolderRemoteFiles(string root) : IRemoteFiles
{
    public int Downloads { get; private set; }
    public int Uploads { get; private set; }
    /// <summary>Simula un errore del server alla rinomina verso questo percorso.</summary>
    public string? FailRenameTo { get; set; }

    public string Local(string remote) => System.IO.Path.Combine(root, remote.TrimStart('/').Replace('/', System.IO.Path.DirectorySeparatorChar));

    public long GetSize(string path) => new FileInfo(Local(path)).Length;
    public bool Exists(string path) => File.Exists(Local(path)) || Directory.Exists(Local(path));
    public IReadOnlyList<string> ListFileNames(string folder) =>
        Directory.GetFiles(Local(folder)).Select(System.IO.Path.GetFileName).OfType<string>().ToList();
    public void Delete(string path) => File.Delete(Local(path));
    public void Rename(string from, string to)
    {
        if (to == FailRenameTo) { FailRenameTo = null; throw new IOException("errore simulato del server"); }
        if (Exists(to)) throw new IOException("la destinazione esiste");   // come SFTP v3
        File.Move(Local(from), Local(to));
    }

    public async Task DownloadAsync(string remotePath, string localPath, Action<long> onBytes, CancellationToken ct)
    {
        Downloads++;
        await using var src = File.OpenRead(Local(remotePath));
        await using var dst = File.Create(localPath);
        await src.CopyToAsync(dst, ct);
        onBytes(dst.Length);
    }

    public async Task UploadAsync(string localPath, string remotePath, Action<long> onBytes, CancellationToken ct)
    {
        Uploads++;
        await using var src = File.OpenRead(localPath);
        await using var dst = File.Create(Local(remotePath));
        await src.CopyToAsync(dst, ct);
        onBytes(dst.Length);
    }

    public async Task<IReadOnlyList<ProbedStream>?> ProbeHeadAsync(string ffprobe, string remotePath, long size, CancellationToken ct) =>
        await WebStreamCheckerService.ProbeLocalStreamsAsync(ffprobe, Local(remotePath), ct);

    public Task<MediaLayout> LayoutAsync(string remotePath, CancellationToken ct) => MediaLayout.InspectFileAsync(Local(remotePath), ct);
}
