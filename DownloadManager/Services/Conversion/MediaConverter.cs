using System.Diagnostics;
using DownloadManager.Helpers;
using DownloadManager.Models;
using DownloadManager.Services.Sftp;
using Microsoft.Extensions.Logging;

namespace DownloadManager.Services.Conversion;

public enum ConvertStage { Analyzing, Waiting, Downloading, Converting, Verifying, Uploading }

public sealed record ConvertProgress(ConvertStage Stage, double Percent, string Text);

public enum ConvertOutcomeKind { Done, Skipped, Failed }

/// <param name="Outputs">Percorsi dei file creati (sul PC o sul server).</param>
/// <param name="SizeAfter">Dimensione totale dei file creati.</param>
public sealed record ConvertOutcome(ConvertOutcomeKind Kind, string Message, IReadOnlyList<string> Outputs,
    long SizeBefore = 0, long SizeAfter = 0, string Detail = "")
{
    public static ConvertOutcome Fail(string message, string detail = "") => new(ConvertOutcomeKind.Failed, message, Array.Empty<string>(), Detail: detail);
    public static ConvertOutcome Skip(string message, long size) => new(ConvertOutcomeKind.Skipped, message, Array.Empty<string>(), size, size);
}

/// <summary>Errore con un messaggio già adatto all'utente.</summary>
public sealed class ConvertException(string message) : Exception(message);

/// <summary>
/// Esegue le conversioni della tab "Converti": legge il file, sceglie cosa fare (vedi
/// <see cref="ConversionPlanner"/>), lancia ffmpeg con i tentativi previsti, verifica il risultato e
/// solo allora lo mette al posto giusto. L'originale non viene mai toccato finché il file nuovo non è
/// stato controllato; sul PC l'originale sostituito va nel Cestino.
/// </summary>
public sealed class MediaConverter
{
    private readonly string _ffmpeg;
    private readonly string _ffprobe;
    private readonly ILogger _logger;

    public MediaConverter(string ffmpegPath, ILogger logger)
    {
        _ffmpeg = ffmpegPath;
        _ffprobe = Path.Combine(Path.GetDirectoryName(ffmpegPath) ?? "", "ffprobe.exe");
        _logger = logger;
    }

    /// <summary>Turno per ffmpeg (una conversione alla volta in tutta l'app). Null = nessuna attesa (test, "Forza").</summary>
    public Func<CancellationToken, Task<IDisposable>>? AcquireSlot { get; init; }

    /// <summary>Come si toglie un file del PC sostituito (di norma: nel Cestino).</summary>
    public Action<string> DeleteLocal { get; init; } = LocalTrash.Delete;

    /// <summary>Pausa: ffmpeg sospeso, trasferimenti fermi.</summary>
    public PauseGate? Gate { get; init; }

    /// <summary>Cartella per i file di lavoro delle conversioni del PC (sottotitoli preparati).</summary>
    public string LocalWorkRoot { get; init; } = Path.Combine(Path.GetTempPath(), "ddl-convert-work");

    /// <summary>Margine di spazio libero richiesto oltre alla dimensione dei file.</summary>
    private const long SpaceMargin = 256L * 1024 * 1024;

    // ============================================================
    //  FILE DEL PC
    // ============================================================

    public async Task<ConvertOutcome> ConvertLocalAsync(string source, ConvertOptions options, Action<ConvertProgress> progress, CancellationToken ct)
    {
        if (!File.Exists(source)) return ConvertOutcome.Fail("File non trovato");
        long sizeBefore = new FileInfo(source).Length;

        progress(new ConvertProgress(ConvertStage.Analyzing, 0, "Analisi"));
        var probe = await ProbeAsync(source, ct);
        if (probe == null || probe.Count == 0) return ConvertOutcome.Fail("File non leggibile (nessuna traccia trovata)");
        var layout = await MediaLayout.InspectFileAsync(source, ct);

        var work = Path.Combine(LocalWorkRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(source))!;
            var inputs = await PrepareInputsAsync(source, source, probe, options, work,
                () => SubtitleSidecars.Find(source, SafeLocalNames(dir), onServer: false),
                (sub, dest) => { File.Copy(sub.Path, dest, overwrite: true); return Task.CompletedTask; }, ct);
            var plan = ConversionPlanner.Plan(probe, layout, Path.GetExtension(source), options, inputs);
            if (plan.Skip) return ConvertOutcome.Skip(plan.SkipReason!, sizeBefore);

            // Nomi decisi (e controllati) prima di lavorare: un nome già usato si scopre subito
            var targets = plan.Outputs.Select(o => Target(source, o, options, File.Exists)).ToList();
            if (plan.Outputs.Any(o => o.HasVideo)) EnsureFreeSpace(dir, sizeBefore + SpaceMargin);

            var created = new List<string>();
            var notes = new List<string>();
            long sizeAfter = 0;
            string verifyText = "";
            for (int n = 0; n < plan.Outputs.Count; n++)
            {
                var output = plan.Outputs[n];
                var target = targets[n];
                var temp = target.Path + ".ddlpart";
                bool keepTemp = false;
                try
                {
                    var (ok, used, err) = await RunAttemptsAsync(source, output, temp, probe.Duration, progress, ct, work);
                    if (!ok) return Failed(created, "Conversione non riuscita", err);

                    progress(new ConvertProgress(ConvertStage.Verifying, 100, "Verifica"));
                    var (problem, vtext) = await VerifyAsync(temp, output, probe, options, inputs, ct);
                    if (problem != null) return Failed(created, problem, $"Codificatore: {used}");
                    verifyText = vtext;

                    // Solo ora l'originale si tocca
                    if (target.ReplacesInPlace)
                    {
                        TryDeleteLocal(source, out var why);
                        if (why != null) notes.Add(why);
                        try { File.Move(temp, target.Path, overwrite: true); }
                        catch (Exception ex)
                        {
                            // Caso quasi impossibile (stessa cartella): il file convertito non va perso
                            keepTemp = true;
                            throw new ConvertException($"Il file convertito è rimasto in «{Path.GetFileName(temp)}» (l'originale è nel Cestino): {ex.Message}");
                        }
                    }
                    else
                    {
                        if (File.Exists(target.Path)) return Failed(created, $"«{Path.GetFileName(target.Path)}» è comparso durante la conversione");
                        File.Move(temp, target.Path, overwrite: false);
                        if (target.DeleteSource)
                        {
                            TryDeleteLocal(source, out var why);
                            if (why != null) notes.Add(why);
                        }
                    }
                    if (target.Note != null) notes.Add(target.Note);
                    created.Add(target.Path);
                    sizeAfter += new FileInfo(target.Path).Length;
                    _logger.LogInformation("[CONVERTI] {File} → {Out} ({Mode}, {Enc})", Path.GetFileName(source), Path.GetFileName(target.Path), options.Preset, used);
                }
                finally { if (!keepTemp) TryDelete(temp); }
            }

            return new ConvertOutcome(ConvertOutcomeKind.Done, Message(plan, notes), created, sizeBefore, sizeAfter, verifyText);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    // ============================================================
    //  FILE DEL SERVER: scarica, converte sul PC, ricarica
    // ============================================================

    /// <param name="tempRoot">Cartella del PC per il lavoro (viene creata e poi svuotata).</param>
    public async Task<ConvertOutcome> ConvertRemoteAsync(IRemoteFiles remote, string remotePath, ConvertOptions options, string tempRoot,
        Action<ConvertProgress> progress, CancellationToken ct)
    {
        progress(new ConvertProgress(ConvertStage.Analyzing, 0, "Analisi sul server"));
        long sizeBefore;
        try { sizeBefore = remote.GetSize(remotePath); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return ConvertOutcome.Fail("File non trovato sul server", ex.Message); }

        var ext = Path.GetExtension(remotePath);
        // Prima si guarda l'inizio del file sul server: se non c'è niente da fare (o il nome scelto è
        // già usato) non si scarica. I profili con i sottotitoli dipendono da file da preparare: si salta il controllo.
        bool needsInputs = options.Preset is ConvertPreset.EmbedSubtitles or ConvertPreset.BurnSubtitles;
        var head = needsInputs ? null : await remote.ProbeHeadAsync(_ffprobe, remotePath, sizeBefore, ct);
        if (head is { Count: > 0 })
        {
            var layout0 = await remote.LayoutAsync(remotePath, ct);
            var quick = ConversionPlanner.Plan(head, layout0, ext, options);
            if (quick.Skip) return ConvertOutcome.Skip(quick.SkipReason!, sizeBefore);
            foreach (var o in quick.Outputs) Target(remotePath, o, options, remote.Exists);
        }

        var folder = remotePath.LastIndexOf('/') is var cut and > 0 ? remotePath[..cut] : "/";
        var work = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            EnsureFreeSpace(work, sizeBefore * 2 + SpaceMargin);
            var local = Path.Combine(work, "source" + ext);

            await TransferAsync(ConvertStage.Downloading, "Download", sizeBefore, progress,
                onBytes => remote.DownloadAsync(remotePath, local, onBytes, ct));
            if (new FileInfo(local).Length != sizeBefore)
                return ConvertOutcome.Fail("Download incompleto", $"{new FileInfo(local).Length} byte invece di {sizeBefore}");

            progress(new ConvertProgress(ConvertStage.Analyzing, 0, "Analisi"));
            var probe = await ProbeAsync(local, ct);
            if (probe == null || probe.Count == 0) return ConvertOutcome.Fail("File non leggibile (nessuna traccia trovata)");
            var inputs = await PrepareInputsAsync(local, remotePath, probe, options, work,
                () => SubtitleSidecars.Find(remotePath, SafeRemoteNames(remote, folder), onServer: true),
                (sub, dest) => sub.OnServer
                    ? remote.DownloadAsync(sub.Path, dest, _ => { }, ct)
                    : Task.Run(() => File.Copy(sub.Path, dest, overwrite: true), ct), ct);
            var plan = ConversionPlanner.Plan(probe, await MediaLayout.InspectFileAsync(local, ct), ext, options, inputs);
            if (plan.Skip) return ConvertOutcome.Skip(plan.SkipReason!, sizeBefore);
            foreach (var o in plan.Outputs) Target(remotePath, o, options, remote.Exists);   // nome libero?

            // Prima si convertono e verificano tutti i file sul PC; il server si tocca solo dopo
            var ready = new List<(PlannedOutput Output, string LocalFile)>();
            string verifyText = "";
            for (int n = 0; n < plan.Outputs.Count; n++)
            {
                var output = plan.Outputs[n];
                var file = Path.Combine(work, $"out{n}{output.Extension}");
                var (ok, used, err) = await RunAttemptsAsync(local, output, file, probe.Duration, progress, ct, work);
                if (!ok) return ConvertOutcome.Fail("Conversione non riuscita", err);
                progress(new ConvertProgress(ConvertStage.Verifying, 100, "Verifica"));
                var (problem, vtext) = await VerifyAsync(file, output, probe, options, inputs, ct);
                if (problem != null) return ConvertOutcome.Fail(problem, $"Codificatore: {used}");
                verifyText = vtext;
                ready.Add((output, file));
            }
            TryDelete(local);   // libera spazio prima dell'upload

            var created = new List<string>();
            var notes = new List<string>();
            long sizeAfter = 0;
            foreach (var (output, file) in ready)
            {
                ct.ThrowIfCancellationRequested();
                var target = Target(remotePath, output, options, remote.Exists);
                var part = target.Path + ".ddlpart";
                long length = new FileInfo(file).Length;

                await TransferAsync(ConvertStage.Uploading, "Upload", length, progress,
                    onBytes => remote.UploadAsync(file, part, onBytes, ct));
                if (remote.GetSize(part) != length)
                {
                    TryRemote(() => remote.Delete(part));
                    return Failed(created, "Upload incompleto", $"sul server {remote.GetSize(part)} byte invece di {length}");
                }

                // Da qui non si annulla più: il file va messo al suo posto o tolto
                if (target.ReplacesInPlace)
                {
                    var old = remotePath + ".ddlold";
                    if (remote.Exists(old)) remote.Delete(old);
                    remote.Rename(remotePath, old);
                    try { remote.Rename(part, target.Path); }
                    catch
                    {
                        TryRemote(() => remote.Rename(old, remotePath));   // si rimette l'originale
                        TryRemote(() => remote.Delete(part));
                        throw;
                    }
                    TryRemote(() => remote.Delete(old));
                }
                else
                {
                    if (remote.Exists(target.Path))
                    {
                        TryRemote(() => remote.Delete(part));
                        return Failed(created, $"«{Path.GetFileName(target.Path)}» è comparso sul server durante la conversione");
                    }
                    remote.Rename(part, target.Path);
                    if (target.DeleteSource) remote.Delete(remotePath);
                }
                if (target.Note != null) notes.Add(target.Note);
                created.Add(target.Path);
                sizeAfter += length;
                _logger.LogInformation("[CONVERTI] {File} → {Out} sul server ({Mode})", remotePath, target.Path, options.Preset);
            }

            return new ConvertOutcome(ConvertOutcomeKind.Done, Message(plan, notes), created, sizeBefore, sizeAfter, verifyText);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private static OutputTarget Target(string source, PlannedOutput output, ConvertOptions options, Func<string, bool> exists) =>
        options.OutputStem is { } stem
            ? OutputNaming.ResolveCustom(source, output, stem, options, exists)
            : OutputNaming.Resolve(source, output, options.EffectiveReplace, exists);

    // ============================================================
    //  SOTTOTITOLI DA AGGIUNGERE O IMPRIMERE
    // ============================================================

    /// <param name="media">File video sul PC (l'originale, o la copia scaricata).</param>
    /// <param name="fetch">Copia un sottotitolo esterno (del PC o del server) nel percorso dato.</param>
    private async Task<PlanInputs?> PrepareInputsAsync(string media, string sourcePath, ProbeOutput probe, ConvertOptions options, string work,
        Func<IReadOnlyList<ExternalSubtitle>> sidecars, Func<ExternalSubtitle, string, Task> fetch, CancellationToken ct)
    {
        switch (options.Preset)
        {
            case ConvertPreset.EmbedSubtitles:
            {
                var chosen = ConversionPlanner.ChooseEmbedSubtitles(options.Track, sidecars());
                var ready = new List<ExternalSubtitle>();
                for (int k = 0; k < chosen.Count; k++)
                {
                    var sub = chosen[k];
                    var ext = Path.GetExtension(sub.Path).ToLowerInvariant();
                    var raw = Path.Combine(work, $"raw{k}{ext}");
                    await fetch(sub, raw);
                    var clean = SubtitleSidecars.CopyAsUtf8(raw, Path.Combine(work, $"sub{k}{ext}"));
                    ready.Add(sub with { Path = clean, OnServer = false });
                }
                return new PlanInputs(EmbedFiles: ready);
            }
            case ConvertPreset.BurnSubtitles:
            {
                var choice = ConversionPlanner.ChooseBurnSubtitle(probe, options.Track, sidecars());
                if (choice == null) return new PlanInputs();
                if (choice.External is { } sub)
                {
                    var ext = Path.GetExtension(sub.Path).ToLowerInvariant();
                    var raw = Path.Combine(work, "raw" + ext);
                    await fetch(sub, raw);
                    SubtitleSidecars.CopyAsUtf8(raw, Path.Combine(work, "burn" + ext));
                    return new PlanInputs(BurnFile: "burn" + ext);
                }
                if (choice.IsImage) return new PlanInputs(BurnImageIndex: choice.InternalIndex);
                // Traccia testuale interna: si estrae in .ass (tiene stili e posizioni)
                var args = new[] { "-hide_banner", "-nostdin", "-y", "-i", media, "-map", $"0:s:{choice.InternalIndex}", "-c:s", "ass", Path.Combine(work, "burn.ass") };
                var (code, err) = await RunFfmpegAsync(args, 0, _ => { }, ct, work);
                if (code != 0) throw new ConvertException($"Il sottotitolo interno non si è potuto leggere: {LastLines(err)}");
                return new PlanInputs(BurnFile: "burn.ass");
            }
            default:
                return null;
        }

    }

    private static IEnumerable<string> SafeLocalNames(string dir)
    {
        try { return Directory.EnumerateFiles(dir).Select(Path.GetFileName).OfType<string>().ToList(); }
        catch { return Array.Empty<string>(); }
    }

    private static IEnumerable<string> SafeRemoteNames(IRemoteFiles remote, string folder)
    {
        try { return remote.ListFileNames(folder); }
        catch { return Array.Empty<string>(); }
    }

    // ============================================================
    //  FFMPEG
    // ============================================================

    private async Task<(bool Ok, string Used, string Error)> RunAttemptsAsync(string input, PlannedOutput output, string outFile,
        double? duration, Action<ConvertProgress> progress, CancellationToken ct, string? workDir = null)
    {
        IDisposable? slot = null;
        if (AcquireSlot != null)
        {
            progress(new ConvertProgress(ConvertStage.Waiting, 0, "In attesa di un'altra conversione"));
            slot = await AcquireSlot(ct);
        }
        try
        {
            string lastError = "";
            foreach (var attempt in output.Attempts)
            {
                ct.ThrowIfCancellationRequested();
                if (Gate != null) await Gate.WaitAsync(ct);
                var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-nostats", "-progress", "pipe:1" };
                if (attempt.HwDecode) args.AddRange(new[] { "-hwaccel", "auto" });
                args.AddRange(new[] { "-i", input });
                args.AddRange(attempt.Args);
                args.AddRange(new[] { "-f", output.Format, outFile });

                progress(new ConvertProgress(ConvertStage.Converting, 0, "Conversione 0%"));
                var sw = Stopwatch.StartNew();
                var (code, err) = await RunFfmpegAsync(args, duration ?? 0,
                    pct => progress(new ConvertProgress(ConvertStage.Converting, pct, $"Conversione {pct}%")), ct, workDir);
                if (code == 0 && File.Exists(outFile) && new FileInfo(outFile).Length > 0)
                {
                    _logger.LogInformation("[CONVERTI] {File}: riuscito con «{Attempt}» in {S:F0} s", Path.GetFileName(input), attempt.Name, sw.Elapsed.TotalSeconds);
                    return (true, attempt.Name, "");
                }
                TryDelete(outFile);
                lastError = LastLines(err);
                _logger.LogInformation("[CONVERTI] «{Attempt}» non riuscito per {File}: {Err}", attempt.Name, Path.GetFileName(input), lastError);
            }
            return (false, "", lastError);
        }
        finally { slot?.Dispose(); }
    }

    private async Task<(int Code, string Err)> RunFfmpegAsync(IEnumerable<string> args, double durationSeconds, Action<int> onPercent,
        CancellationToken ct, string? workDir = null)
    {
        var psi = new ProcessStartInfo { FileName = _ffmpeg, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        if (workDir != null) psi.WorkingDirectory = workDir;
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        ChildProcessJob.Add(proc);
        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }   // il PC resta reattivo

        // Pausa: il processo si sospende e riparte dallo stesso punto
        void OnGate(bool paused) { if (paused) ProcessSuspender.Suspend(proc); else ProcessSuspender.Resume(proc); }
        if (Gate != null)
        {
            Gate.Changed += OnGate;
            if (Gate.IsPaused) ProcessSuspender.Suspend(proc);
        }

        var stderr = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        int last = -1;
        try
        {
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync(ct)) != null)
            {
                if (durationSeconds <= 0 || !line.StartsWith("out_time_us=", StringComparison.Ordinal)) continue;
                if (!long.TryParse(line.AsSpan("out_time_us=".Length), out var us)) continue;
                int pct = (int)Math.Clamp(us / 1_000_000.0 / durationSeconds * 100, 0, 99);
                if (pct != last) { last = pct; onPercent(pct); }
            }
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { await proc.WaitForExitAsync(CancellationToken.None); } catch { }
            throw;
        }
        finally
        {
            if (Gate != null) Gate.Changed -= OnGate;
        }
        return (proc.ExitCode, await stderr);
    }

    private async Task<ProbeOutput?> ProbeAsync(string file, CancellationToken ct)
    {
        if (!File.Exists(_ffprobe)) throw new ConvertException("ffprobe.exe non trovato accanto a ffmpeg");
        try { return await WebStreamCheckerService.ProbeLocalStreamsAsync(_ffprobe, file, ct) as ProbeOutput; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogInformation("[CONVERTI] {File} non leggibile: {Msg}", Path.GetFileName(file), ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Controlla il file prodotto prima di usarlo: si legge, ha le tracce attese, non è più corto
    /// dell'originale e (profili web) si riproduce davvero nei browser. Null = tutto bene.
    /// </summary>
    private async Task<(string? Problem, string Text)> VerifyAsync(string file, PlannedOutput output, ProbeOutput source, ConvertOptions options,
        PlanInputs? inputs, CancellationToken ct)
    {
        if (!File.Exists(file) || new FileInfo(file).Length == 0) return ("Il file convertito è vuoto", "");
        if (output.Format == "srt") return (null, "");

        var result = await ProbeAsync(file, ct);
        if (result == null || result.Count == 0) return ("Il file convertito non si legge", "");
        var preset = options.Preset;

        if (output.HasVideo)
        {
            if (!result.Any(s => s.Type == "video" && !s.IsAttachedPic)) return ("Nel file convertito manca il video", "");
            int srcAudio = source.Count(s => s.Type == "audio");
            int outAudio = result.Count(s => s.Type == "audio");
            // Chat 480p e AVI tengono di proposito solo la traccia principale
            int expected = preset is ConvertPreset.Mobile480 or ConvertPreset.AviXvid ? Math.Min(1, srcAudio) : srcAudio;
            if (outAudio < expected) return ($"Nel file convertito mancano tracce audio ({outAudio} di {expected})", "");
            if (preset == ConvertPreset.EmbedSubtitles && inputs?.EmbedFiles is { Count: > 0 } added
                && result.Count(s => s.Type == "subtitle") < added.Count)
                return ("Nel file convertito mancano i sottotitoli aggiunti", "");
        }
        else if (!result.Any(s => s.Type == "audio")) return ("Nel file convertito manca l'audio", "");

        // Un file troncato è il rischio peggiore: non deve sostituire l'originale
        if (source.Duration is > 0 && result.Duration is { } d && d < source.Duration.Value * 0.97 - 2)
            return ($"Il file convertito è più corto ({WebStreamCheckerService.FormatDuration(d)} invece di {WebStreamCheckerService.FormatDuration(source.Duration.Value)})", "");

        if (preset is ConvertPreset.WebAuto or ConvertPreset.WebH264 or ConvertPreset.Web720 or ConvertPreset.WebAudio or ConvertPreset.BurnSubtitles)
        {
            // "Solo audio" non tocca il video: si giudica solo l'audio
            IReadOnlyList<ProbedStream> judged = preset == ConvertPreset.WebAudio ? result.Where(s => s.Type != "video").ToList() : result;
            var (level, shortText, detail) = WebStreamRules.Evaluate(judged);
            if (level == WebStreamLevel.Bad) return ($"Il risultato non è adatto al web: {shortText}", detail);
            return (null, level == WebStreamLevel.Ok ? "Verificato: si riproduce nei browser" : $"Verificato: {shortText}");
        }
        return (null, "Verificato");
    }

    // ============================================================
    //  UTILITÀ
    // ============================================================

    private static async Task TransferAsync(ConvertStage stage, string label, long total, Action<ConvertProgress> progress,
        Func<Action<long>, Task> run)
    {
        int last = -1;
        progress(new ConvertProgress(stage, 0, $"{label} 0%"));
        await run(bytes =>
        {
            int pct = total > 0 ? (int)Math.Clamp(bytes * 100.0 / total, 0, 100) : 0;
            if (pct == last) return;
            last = pct;
            progress(new ConvertProgress(stage, pct, $"{label} {pct}%"));
        });
    }

    private static void EnsureFreeSpace(string folder, long needed)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (string.IsNullOrEmpty(root)) return;
            var free = new DriveInfo(root).AvailableFreeSpace;
            if (free < needed)
                throw new ConvertException($"Spazio insufficiente su {root}: servono {needed / 1024.0 / 1024 / 1024:F1} GB, liberi {free / 1024.0 / 1024 / 1024:F1} GB");
        }
        catch (ConvertException) { throw; }
        catch { /* disco di rete o non leggibile: si prova comunque */ }
    }

    private void TryDeleteLocal(string path, out string? problem)
    {
        problem = null;
        try { DeleteLocal(path); }
        catch (Exception ex)
        {
            // Nel Cestino non è andato (es. disco di rete): si elimina
            try { File.Delete(path); }
            catch { problem = $"L'originale non si è potuto eliminare: {ex.Message}"; }
        }
    }

    private static ConvertOutcome Failed(List<string> created, string message, string detail = "")
    {
        var extra = created.Count > 0 ? $" (già creati: {string.Join(", ", created.Select(Path.GetFileName))})" : "";
        return new ConvertOutcome(ConvertOutcomeKind.Failed, message + extra, created, Detail: detail);
    }

    private static string Message(ConversionPlan plan, List<string> notes) =>
        notes.Count == 0 ? plan.Summary : plan.Summary + " · " + string.Join(" · ", notes);

    private static void TryRemote(Action a) { try { a(); } catch { } }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string LastLines(string text) =>
        string.Join(" | ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(2));
}

/// <summary>File del PC sostituiti: vanno nel Cestino di Windows (si possono recuperare).</summary>
public static class LocalTrash
{
    public static void Delete(string path) =>
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
}
