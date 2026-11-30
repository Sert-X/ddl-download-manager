using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DownloadManager.Models;
using DownloadManager.Persistence;
using DownloadManager.Services.Conversion;
using DownloadManager.Services.Download;
using DownloadManager.Services.Sftp;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace DownloadManager.ViewModels;

/// <summary>Un file o una cartella del server da accodare.</summary>
public sealed record RemoteConvertItem(string Path, bool IsDirectory, long Size);

/// <summary>Voce del menu "Formato audio".</summary>
public sealed record AudioFormatOption(AudioExtractFormat Format, string Title)
{
    public override string ToString() => Title;
}

/// <summary>
/// Tab "Converti": coda di conversioni per file del PC e dei server SFTP. I file aggiunti restano
/// "Pronti" finché non si avviano (▶ sulla riga o "Avvia tutti"); poi uno alla volta, nell'ordine della
/// lista. "Forza" fa partire subito un file, anche se un altro è in corso. ffmpeg usa lo stesso turno
/// delle conversioni a fine download (tranne i forzati). I file del server si scaricano in una cartella
/// temporanea del PC, si convertono e si ricaricano, con una connessione propria.
/// </summary>
public partial class ConvertTabViewModel : ViewModelBase
{
    private readonly FfmpegLocator _ffmpeg;
    private readonly AppSettings _settings;
    private readonly Action _saveSettings;
    private readonly SftpSessionLimiter _limiter;
    private readonly SharedState _shared;
    private readonly ILogger _logger;
    private int _nextId;
    private bool _pumping;
    private readonly SemaphoreSlim _inspectLock = new(1, 1);

    /// <summary>Cartella del PC per i file scaricati dal server durante la conversione.</summary>
    public static string TempRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DDLDownloadManager", "convert-temp");

    /// <summary>Una cartella del PC è cambiata (file convertiti): il browser SFTP la rilegge.</summary>
    public Action? LocalFilesChanged { get; set; }

    public ObservableCollection<ConvertJob> Jobs { get; } = new();
    public IReadOnlyList<ConvertPresetOption> Presets => ConvertPresetOption.All;
    public IReadOnlyList<AudioFormatOption> AudioFormats { get; } =
        Enum.GetValues<AudioExtractFormat>().Select(f => new AudioFormatOption(f, ConvertPresetOption.AudioFormatName(f))).ToList();
    public ObservableCollection<RemoteServerTab> SftpServers => _shared.SftpServers;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEncoder), nameof(ShowHevcChoice), nameof(ShowReplace), nameof(ReplaceNote), nameof(ShowAudioFormat), nameof(ShowTrackNote), nameof(ShowSuffix))]
    private ConvertPresetOption _selectedPreset;

    [ObservableProperty] private AudioFormatOption _selectedAudioFormat;

    /// <summary>Suffisso del nome proposto con "Tieni l'originale" (per profilo, es. ".web").</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSuffixError), nameof(IsDefaultSuffix), nameof(SuffixExample), nameof(ReplaceNote))] private string _nameSuffix = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSuffixError))] private string _suffixError = "";
    public bool HasSuffixError => SuffixError.Length > 0;
    public bool ShowSuffix => SelectedPreset.ProducesVideo && SelectedPreset.DefaultSuffix.Length > 0;
    public bool IsDefaultSuffix => NameSuffix == SelectedPreset.DefaultSuffix;
    public string SuffixExample => HasSuffixError
        ? SuffixError
        : $"Es. «Film.mkv» → «Film{NameSuffix}{Models.ConvertJob.ExpectedExtension(CurrentOptions(), ".mkv", null)}»" +
          (SelectedPreset.CanReplace ? " · con «Sostituisci l'originale» il nome resta quello dell'originale" : "");
    [ObservableProperty] private bool _useGpu;
    [ObservableProperty] private bool _hevcToH264;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ReplaceNote))] private bool _replaceOriginal;
    [ObservableProperty] private bool _includeSubfolders;
    [ObservableProperty] private RemoteServerTab? _selectedServer;
    /// <summary>"Pausa tutti": i file in corso si sospendono e non ne partono altri.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PauseAllText))] private bool _isPaused;
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private string _queueStats = "";
    [ObservableProperty] private bool _isAdding;

    public bool ShowEncoder => SelectedPreset.UsesEncoder;
    public bool ShowHevcChoice => SelectedPreset.ShowsHevcChoice;
    public bool ShowReplace => SelectedPreset.CanReplace;
    public bool ShowAudioFormat => SelectedPreset.ShowsAudioFormat;
    public bool ShowTrackNote => SelectedPreset.NeedsTrackChoice;
    public bool HasServers => SftpServers.Count > 0;
    public bool HasJobs => Jobs.Count > 0;
    public bool HasActiveJobs => Jobs.Any(j => j.CanStop);
    public bool HasStartable => Jobs.Any(j => j.CanStart);
    public string PauseAllText => IsPaused ? "Riprendi tutti" : "Pausa tutti";
    /// <summary>"Pausa / Riprendi tutti" ha senso solo con file in corso, in pausa o in coda.</summary>
    public bool CanTogglePauseAll => Jobs.Any(j => j.Status is ConvertJobStatus.Running or ConvertJobStatus.Paused or ConvertJobStatus.Queued);
    public string ReplaceNote => ReplaceOriginal
        ? "Il file nuovo prende il posto dell'originale solo dopo essere stato verificato. Sul PC l'originale va nel Cestino; sul server viene eliminato. Il nome proposto è quello dell'originale (puoi cambiarlo nella colonna «Nome finale»)."
        : $"Il file convertito viene salvato accanto all'originale, con un nome diverso (es. «{ExampleName}»): lo puoi cambiare nella colonna «Nome finale», ma non può restare uguale all'originale.";

    /// <summary>Nome d'esempio con il suffisso scelto ("Film.web.mp4").</summary>
    private string ExampleName =>
        "Film" + (HasSuffixError || !ShowSuffix ? SelectedPreset.DefaultSuffix : NameSuffix)
               + Models.ConvertJob.ExpectedExtension(CurrentOptions(), ".mkv", null);

    /// <summary>Per l'indicatore della tab: conversioni in corso o in coda.</summary>
    public bool IsBusy => Jobs.Any(j => j.Status is ConvertJobStatus.Queued or ConvertJobStatus.Running or ConvertJobStatus.Paused);
    public bool HasFailures => Jobs.Any(j => j.IsFailed);

    public ConvertTabViewModel(FfmpegLocator ffmpeg, SettingsService settings, SftpSessionLimiter limiter, SharedState shared, ILogger logger)
        : this(ffmpeg, settings.Current, settings.Save, limiter, shared, logger) { }

    /// <param name="settings">Impostazioni da cui leggere e in cui salvare le scelte.</param>
    /// <param name="saveSettings">Salva le impostazioni (nei test: niente).</param>
    public ConvertTabViewModel(FfmpegLocator ffmpeg, AppSettings settings, Action saveSettings, SftpSessionLimiter limiter, SharedState shared, ILogger logger)
    {
        _ffmpeg = ffmpeg;
        _settings = settings;
        _saveSettings = saveSettings;
        _limiter = limiter;
        _shared = shared;
        _logger = logger;

        _selectedPreset = ConvertPresetOption.For(settings.ConvertPreset);
        _selectedAudioFormat = AudioFormats.FirstOrDefault(f => f.Format == settings.ConvertAudioFormat) ?? AudioFormats[0];
        _useGpu = settings.ConvertEncoder == ConvertEncoder.Gpu;
        _hevcToH264 = settings.ConvertHevcToH264;
        _replaceOriginal = settings.ConvertReplaceOriginal;
        _includeSubfolders = settings.ConvertIncludeSubfolders;
        _nameSuffix = SavedSuffix(_selectedPreset);

        Jobs.CollectionChanged += OnJobsChanged;
        SftpServers.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasServers));
            if (SelectedServer == null || !SftpServers.Contains(SelectedServer)) SelectedServer = SftpServers.FirstOrDefault();
        };
        SelectedServer = SftpServers.FirstOrDefault();
        UpdateStats();

        // Resti di una conversione interrotta (app chiusa durante il lavoro)
        _ = Task.Run(() =>
        {
            try { if (Directory.Exists(TempRoot)) Directory.Delete(TempRoot, recursive: true); } catch { }
        });
    }

    // ------------------------------------------------------------ scelte salvate

    partial void OnSelectedPresetChanged(ConvertPresetOption value)
    {
        Save(s => s.ConvertPreset = value.Preset);
        _loadingSuffix = true;
        NameSuffix = SavedSuffix(value);
        _loadingSuffix = false;
        SuffixError = "";
        OnPropertyChanged(nameof(IsDefaultSuffix));
        OnPropertyChanged(nameof(SuffixExample));
    }

    private bool _loadingSuffix;

    private string SavedSuffix(ConvertPresetOption preset) =>
        _settings.ConvertSuffixes.TryGetValue(preset.Preset.ToString(), out var s) && OutputNaming.ValidateSuffix(s) == null ? s : preset.DefaultSuffix;

    /// <summary>
    /// Suffisso cambiato: se valido si salva per questo profilo e si aggiornano i nomi proposti delle righe
    /// non ancora avviate dello stesso profilo (quelle con un nome scritto a mano restano come sono).
    /// </summary>
    partial void OnNameSuffixChanged(string? oldValue, string newValue)
    {
        if (_loadingSuffix) return;
        var problem = OutputNaming.ValidateSuffix(newValue);
        SuffixError = problem ?? "";
        OnPropertyChanged(nameof(SuffixExample));
        if (problem != null) return;

        var preset = SelectedPreset;
        Save(s =>
        {
            if (newValue == preset.DefaultSuffix) s.ConvertSuffixes.Remove(preset.Preset.ToString());
            else s.ConvertSuffixes[preset.Preset.ToString()] = newValue;
        });
        foreach (var job in Jobs.Where(j => j.Options.Preset == preset.Preset && j.CanEdit && !j.Options.EffectiveReplace))
        {
            if (job.OutputStem != job.SuggestedStem) continue;   // nome scritto a mano
            var stem = OutputNaming.SuggestStem(job.SourcePath, job.Options with { NameSuffix = newValue });
            job.SuggestedStem = stem;
            job.OutputStem = stem;
        }
    }

    [RelayCommand]
    private void ResetSuffix() => NameSuffix = SelectedPreset.DefaultSuffix;
    partial void OnSelectedAudioFormatChanged(AudioFormatOption value) => Save(s => s.ConvertAudioFormat = value.Format);
    partial void OnUseGpuChanged(bool value) => Save(s => s.ConvertEncoder = value ? ConvertEncoder.Gpu : ConvertEncoder.Cpu);
    partial void OnHevcToH264Changed(bool value) => Save(s => s.ConvertHevcToH264 = value);
    partial void OnReplaceOriginalChanged(bool value) => Save(s => s.ConvertReplaceOriginal = value);
    partial void OnIncludeSubfoldersChanged(bool value) => Save(s => s.ConvertIncludeSubfolders = value);

    private void Save(Action<AppSettings> change)
    {
        change(_settings);
        _saveSettings();
    }

    private ConvertOptions CurrentOptions() => new(SelectedPreset.Preset,
        UseGpu ? ConvertEncoder.Gpu : ConvertEncoder.Cpu, HevcToH264, ReplaceOriginal, SelectedAudioFormat.Format,
        NameSuffix: HasSuffixError ? null : NameSuffix);

    // ------------------------------------------------------------ accodamento

    /// <summary>File e cartelle del PC (le cartelle si espandono nei video che contengono).</summary>
    public async Task AddLocalAsync(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        if (list.Count == 0) return;
        var options = CurrentOptions();
        bool recurse = IncludeSubfolders;
        IsAdding = true;
        try
        {
            var (files, ignored) = await Task.Run(() => ExpandLocal(list, recurse));
            Enqueue(files.Select(f => (f.Path, (SftpConfig?)null, f.Size)), options, ignored);
        }
        catch (Exception ex)
        {
            StatusMessage = $"❌ Lettura delle cartelle non riuscita: {ex.Message}";
        }
        finally { IsAdding = false; }
    }

    /// <summary>File e cartelle di un server (le cartelle si leggono con una connessione propria).</summary>
    public async Task AddRemoteAsync(SftpConfig server, IReadOnlyList<RemoteConvertItem> items)
    {
        if (items.Count == 0) return;
        var options = CurrentOptions();
        bool recurse = IncludeSubfolders;
        var files = new List<(string Path, long Size)>();
        int ignored = 0;
        foreach (var f in items.Where(i => !i.IsDirectory))
        {
            if (IsVideo(f.Path)) files.Add((f.Path, f.Size)); else ignored++;
        }

        var folders = items.Where(i => i.IsDirectory).ToList();
        if (folders.Count > 0)
        {
            IsAdding = true;
            StatusMessage = $"Lettura delle cartelle su {server.Name}…";
            try
            {
                var (found, skipped) = await Task.Run(async () =>
                {
                    await _limiter.AcquireAsync();
                    try
                    {
                        using var client = await SshNetConnector.ConnectAsync(server);
                        var acc = new List<(string, long)>();
                        int other = 0;
                        foreach (var folder in folders) other += ListRemote(client, folder.Path, recurse ? 8 : 0, acc);
                        return (acc, other);
                    }
                    finally { _limiter.Release(); }
                });
                files.AddRange(found);
                ignored += skipped;
            }
            catch (Exception ex)
            {
                StatusMessage = $"❌ Lettura delle cartelle su {server.Name} non riuscita: {ex.Message}";
                return;
            }
            finally { IsAdding = false; }
        }
        Enqueue(files.Select(f => (f.Path, (SftpConfig?)server, f.Size)), options, ignored);
    }

    private void Enqueue(IEnumerable<(string Path, SftpConfig? Server, long Size)> files, ConvertOptions options, int ignored)
    {
        int added = 0, duplicates = 0;
        var newJobs = new List<ConvertJob>();
        foreach (var (path, server, size) in files)
        {
            bool already = Jobs.Any(j => !j.IsFinished && j.SourcePath == path &&
                                         string.Equals(j.Server?.ServerKey, server?.ServerKey, StringComparison.OrdinalIgnoreCase));
            if (already) { duplicates++; continue; }
            var job = new ConvertJob { Id = ++_nextId, SourcePath = path, Server = server, Options = options, SizeBefore = size };
            job.SuggestedStem = OutputNaming.SuggestStem(path, options);
            job.OutputStem = job.SuggestedStem;
            job.PropertyChanged += OnJobPropertyChanged;
            ValidateName(job);
            Jobs.Add(job);
            newJobs.Add(job);
            added++;
        }

        var parts = new List<string>();
        if (added > 0) parts.Add(added == 1 ? "1 video aggiunto" : $"{added} video aggiunti");
        if (duplicates > 0) parts.Add(duplicates == 1 ? "1 già in lista" : $"{duplicates} già in lista");
        if (ignored > 0) parts.Add(ignored == 1 ? "1 file non video ignorato" : $"{ignored} file non video ignorati");
        StatusMessage = added > 0
            ? $"✅ {string.Join(" · ", parts)} ({ConvertPresetOption.ShortName(options.Preset)}). Controlla i nomi e premi ▶ sulla riga o «Avvia tutti»."
            : $"⚠ Nessun video aggiunto{(parts.Count > 0 ? ": " + string.Join(" · ", parts) : "")}";

        var toInspect = newJobs.Where(j => j.NeedsTrack).ToList();
        if (toInspect.Count > 0) _ = InspectAsync(toInspect);
        UpdateStats();
    }

    private static bool IsVideo(string path) => WebStreamCheckerService.VideoExtensions.Contains(Path.GetExtension(path));

    private static (List<(string Path, long Size)> Files, int Ignored) ExpandLocal(List<string> paths, bool recurse)
    {
        var files = new List<(string, long)>();
        int ignored = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recurse,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
        };
        foreach (var p in paths)
        {
            if (Directory.Exists(p))
            {
                foreach (var f in Directory.EnumerateFiles(p, "*", options).Order(new Helpers.NaturalSortComparer()))
                {
                    if (IsVideo(f)) files.Add((f, new FileInfo(f).Length)); else ignored++;
                }
            }
            else if (File.Exists(p))
            {
                if (IsVideo(p)) files.Add((p, new FileInfo(p).Length)); else ignored++;
            }
        }
        return (files, ignored);
    }

    /// <summary>Video sotto una cartella del server (ordine naturale). Restituisce quanti file non video ha incontrato.</summary>
    private static int ListRemote(SftpClient client, string folder, int depth, List<(string, long)> acc)
    {
        int ignored = 0;
        var entries = client.ListDirectory(folder).Where(e => e.Name is not ("." or "..")).ToList();
        foreach (var f in entries.Where(e => !e.IsDirectory).OrderBy(e => e.Name, new Helpers.NaturalSortComparer()))
        {
            if (!f.IsRegularFile) continue;
            if (IsVideo(f.FullName)) acc.Add((f.FullName, f.Length)); else ignored++;
        }
        if (depth > 0)
            foreach (var d in entries.Where(e => e.IsDirectory).OrderBy(e => e.Name, new Helpers.NaturalSortComparer()))
                ignored += ListRemote(client, d.FullName, depth - 1, acc);
        return ignored;
    }

    // ------------------------------------------------------------ nome del file convertito

    private void OnJobPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is ConvertJob job && e.PropertyName is nameof(ConvertJob.OutputStem) or nameof(ConvertJob.SelectedTrack))
            ValidateName(job);
        if (e.PropertyName == nameof(ConvertJob.Status)) UpdateStats();
    }

    /// <summary>Controlla il nome scelto: valido, diverso dall'originale se l'originale resta, non già usato (sul PC).</summary>
    public void ValidateName(ConvertJob job)
    {
        var opts = job.EffectiveOptions;
        var problem = OutputNaming.ValidateStem(job.OutputStem, job.SourcePath, opts);
        if (problem == null && !job.IsRemote && !job.OutputExtension.Contains('‹'))
        {
            var target = Path.Combine(job.Folder, job.OutputStem.Trim() + job.OutputExtension);
            bool sameAsSource = string.Equals(Path.GetFullPath(target), Path.GetFullPath(job.SourcePath), StringComparison.OrdinalIgnoreCase);
            if (!sameAsSource && File.Exists(target)) problem = $"Esiste già «{Path.GetFileName(target)}»: scegli un altro nome";
        }
        job.NameError = problem ?? "";
        OnPropertyChanged(nameof(HasStartable));
    }

    // ------------------------------------------------------------ tracce (audio da estrarre, sottotitoli)

    /// <summary>Legge le tracce dei file (e i sottotitoli accanto) per riempire la colonna "Traccia".</summary>
    private async Task InspectAsync(List<ConvertJob> jobs)
    {
        foreach (var j in jobs) { j.IsInspecting = true; j.TrackHint = "Lettura delle tracce…"; }
        await _inspectLock.WaitAsync();
        try
        {
            var ffmpeg = _ffmpeg.GetFfmpegPath();
            if (ffmpeg == null) { foreach (var j in jobs) Done(j, null, Array.Empty<ExternalSubtitle>(), "ffmpeg non trovato"); return; }
            var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");

            foreach (var j in jobs.Where(j => !j.IsRemote))
            {
                var (streams, subs, err) = await Task.Run(async () =>
                {
                    try
                    {
                        var s = await WebStreamCheckerService.ProbeLocalStreamsAsync(ffprobe, j.SourcePath, CancellationToken.None);
                        var names = Directory.EnumerateFiles(j.Folder).Select(Path.GetFileName).OfType<string>();
                        return (s, (IReadOnlyList<ExternalSubtitle>)SubtitleSidecars.Find(j.SourcePath, names, onServer: false), (string?)null);
                    }
                    catch (Exception ex) { return ((List<ProbedStream>?)null, (IReadOnlyList<ExternalSubtitle>)Array.Empty<ExternalSubtitle>(), ex.Message); }
                });
                Done(j, streams, subs, err);
            }

            foreach (var group in jobs.Where(j => j.IsRemote).GroupBy(j => j.Server!.ServerKey))
            {
                var server = group.First().Server!;
                try
                {
                    await Task.Run(async () =>
                    {
                        await _limiter.AcquireAsync();
                        try
                        {
                            using var client = await SshNetConnector.ConnectAsync(server);
                            var fs = new SshNetRemoteFiles(client);
                            var listings = new Dictionary<string, IReadOnlyList<string>>();
                            foreach (var j in group)
                            {
                                var streams = await fs.ProbeHeadAsync(ffprobe, j.SourcePath, j.SizeBefore, CancellationToken.None);
                                if (!listings.TryGetValue(j.Folder, out var names))
                                {
                                    try { names = fs.ListFileNames(j.Folder); } catch { names = Array.Empty<string>(); }
                                    listings[j.Folder] = names;
                                }
                                var subs = SubtitleSidecars.Find(j.SourcePath, names, onServer: true);
                                Dispatcher.UIThread.Post(() => Done(j, streams, subs, streams == null ? "tracce non lette" : null));
                            }
                        }
                        finally { _limiter.Release(); }
                    });
                }
                catch (Exception ex)
                {
                    foreach (var j in group) Done(j, null, Array.Empty<ExternalSubtitle>(), $"server non raggiungibile: {ex.Message}");
                }
            }
        }
        finally { _inspectLock.Release(); }
    }

    /// <summary>Riempie le scelte della riga in base al profilo.</summary>
    private void Done(ConvertJob job, IReadOnlyList<ProbedStream>? streams, IReadOnlyList<ExternalSubtitle> externals, string? error)
    {
        var choices = new List<TrackChoice>();
        string hint = "";
        var list = streams ?? Array.Empty<ProbedStream>();
        switch (job.Options.Preset)
        {
            case ConvertPreset.ExtractAudio:
            {
                var audio = list.Where(s => s.Type == "audio").ToList();
                choices.Add(new TrackChoice("Automatica (italiano, o la principale)"));
                for (int i = 0; i < audio.Count; i++) choices.Add(new TrackChoice(ConversionPlanner.AudioLabel(audio[i], i), InternalIndex: i));
                if (audio.Count > 1) choices.Add(new TrackChoice($"Tutte le {audio.Count} tracce (un file ciascuna)", All: true));
                hint = streams == null ? "" : audio.Count == 0 ? "Nessuna traccia audio" : $"{audio.Count} tracce audio";
                break;
            }
            case ConvertPreset.BurnSubtitles:
            {
                var subs = list.Where(s => s.Type == "subtitle").ToList();
                choices.Add(new TrackChoice("Automatico (file accanto, poi italiano interno)"));
                foreach (var e in externals) choices.Add(new TrackChoice(SubtitleSidecars.Label(e), External: e));
                for (int i = 0; i < subs.Count; i++)
                    choices.Add(new TrackChoice(ConversionPlanner.SubtitleLabel(subs[i], i), InternalIndex: i, IsImage: !ConversionPlanner.IsTextSubtitle(subs[i].Codec)));
                hint = externals.Count + subs.Count == 0 ? "Nessun sottotitolo trovato: scegline uno con «Sottotitolo…»" : $"{externals.Count} file esterni · {subs.Count} interni";
                break;
            }
            case ConvertPreset.EmbedSubtitles:
            {
                choices.Add(new TrackChoice(externals.Count > 0 ? $"Tutti i file trovati ({externals.Count})" : "Tutti i file trovati (nessuno)"));
                foreach (var e in externals) choices.Add(new TrackChoice(SubtitleSidecars.Label(e), External: e));
                hint = externals.Count == 0 ? "Nessun sottotitolo accanto al video: scegline uno con «Sottotitolo…»" : $"{externals.Count} file trovati accanto al video";
                break;
            }
        }
        job.TrackChoices.Clear();
        foreach (var c in choices) job.TrackChoices.Add(c);
        job.SelectedTrack = job.TrackChoices.FirstOrDefault();
        job.IsInspecting = false;
        job.TrackHint = error != null ? $"Tracce non lette ({error}): si userà la scelta automatica" : hint;
    }

    /// <summary>Sottotitolo scelto dall'utente (file del PC): si aggiunge alle scelte della riga e si seleziona.</summary>
    public void AddSubtitleFile(ConvertJob job, string localPath)
    {
        var (lang, forced) = SubtitleSidecars.Describe(Path.GetFileNameWithoutExtension(localPath));
        var sub = new ExternalSubtitle(localPath, OnServer: false, lang, forced);
        var choice = new TrackChoice("Scelto: " + SubtitleSidecars.Label(sub)["File: ".Length..], External: sub);
        job.TrackChoices.Add(choice);
        job.SelectedTrack = choice;
        job.TrackHint = "File scelto dal PC";
    }

    // ------------------------------------------------------------ esecuzione

    private async void Pump()
    {
        if (_pumping) return;
        _pumping = true;
        try
        {
            while (!IsPaused && Jobs.FirstOrDefault(j => j.Status == ConvertJobStatus.Queued && !j.IsForced) is { } job)
                await RunJobAsync(job, forced: false);
        }
        catch (Exception ex) { _logger.LogError(ex, "[CONVERTI] Errore nella coda"); }
        finally
        {
            _pumping = false;
            UpdateStats();
        }
    }

    private async Task RunJobAsync(ConvertJob job, bool forced)
    {
        var cts = new CancellationTokenSource();
        job.Cancellation = cts;
        job.Status = ConvertJobStatus.Running;
        job.StageText = "Avvio";
        job.Percent = 0;
        job.ResultText = job.ResultDetail = "";
        UpdateStats();

        void Progress(ConvertProgress p) => Dispatcher.UIThread.Post(() =>
        {
            if (!job.IsActive) return;
            job.StageText = p.Text;
            job.Percent = p.Percent;
        });

        ConvertOutcome outcome;
        bool stopped = false;
        var options = job.EffectiveOptions;
        try
        {
            var ffmpeg = _ffmpeg.GetFfmpegPath() ?? throw new ConvertException("ffmpeg.exe non trovato");
            var converter = new MediaConverter(ffmpeg, _logger)
            {
                // I forzati non aspettano le altre conversioni
                AcquireSlot = forced ? null : SharedSlotAsync,
                Gate = job.Gate
            };
            var token = cts.Token;
            outcome = job.Server is { } server
                ? await Task.Run(() => RunRemoteAsync(converter, server, job, options, Progress, token), token)
                : await Task.Run(() => converter.ConvertLocalAsync(job.SourcePath, options, Progress, token), token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            outcome = new ConvertOutcome(ConvertOutcomeKind.Failed, "Fermato: l'originale non è stato toccato", Array.Empty<string>());
            stopped = true;
        }
        catch (ConvertException ex) { outcome = ConvertOutcome.Fail(ex.Message); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[CONVERTI] {File} non riuscito", job.SourcePath);
            outcome = ConvertOutcome.Fail(ex.Message);
        }
        finally
        {
            job.Cancellation = null;
            job.Gate.Resume();
            cts.Dispose();
        }

        job.Status = stopped ? ConvertJobStatus.Stopped : outcome.Kind switch
        {
            ConvertOutcomeKind.Done => ConvertJobStatus.Done,
            ConvertOutcomeKind.Skipped => ConvertJobStatus.Skipped,
            _ => ConvertJobStatus.Failed
        };
        job.IsForced = false;
        job.Percent = job.IsDone ? 100 : 0;
        job.StageText = "";
        job.ResultText = outcome.Message;
        job.ResultDetail = string.Join("\n", new[] { outcome.Message, outcome.Detail }.Concat(outcome.Outputs.Select(o => "→ " + o))
            .Where(t => !string.IsNullOrWhiteSpace(t)));
        job.Outputs = outcome.Outputs;
        job.SizeAfter = outcome.SizeAfter;

        if (outcome.Kind == ConvertOutcomeKind.Done || outcome.Outputs.Count > 0)
        {
            if (job.Server is { } s) SftpChangeHub.Publish(s.ServerKey, new SftpRemoteChange(job.Folder));
            else LocalFilesChanged?.Invoke();
            // I nomi delle altre righe nella stessa cartella possono essere diventati occupati
            foreach (var other in Jobs.Where(o => o.CanEdit && o.Folder == job.Folder)) ValidateName(other);
        }
        UpdateStats();
    }

    private async Task<ConvertOutcome> RunRemoteAsync(MediaConverter converter, SftpConfig server, ConvertJob job, ConvertOptions options,
        Action<ConvertProgress> progress, CancellationToken ct)
    {
        progress(new ConvertProgress(ConvertStage.Analyzing, 0, "Connessione al server"));
        await _limiter.AcquireAsync(ct);
        try
        {
            SftpClient client;
            try { client = await SshNetConnector.ConnectAsync(server, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ConvertException($"Connessione a {server.Name} non riuscita: {ex.Message}");
            }
            using (client)
            {
                // Fermando si chiude la connessione: sblocca un trasferimento fermo
                using var reg = ct.Register(() => { try { client.Disconnect(); } catch { } });
                return await converter.ConvertRemoteAsync(new SshNetRemoteFiles(client, job.Gate), job.SourcePath, options, TempRoot, progress, ct);
            }
        }
        finally { _limiter.Release(); }
    }

    /// <summary>Lo stesso turno delle conversioni a fine download; i download accodati prima passano davanti.</summary>
    private static async Task<IDisposable> SharedSlotAsync(CancellationToken ct)
    {
        await ConversionQueue.EnterAsync(() => false, ct, order: (1L << 40) + Environment.TickCount64);
        return new SlotRelease();
    }

    private sealed class SlotRelease : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) ConversionQueue.Release(); }
    }

    // ------------------------------------------------------------ comandi sulle righe

    /// <summary>▶: in coda (partono uno alla volta nell'ordine della lista). Restituisce quanti non sono partiti per il nome.</summary>
    public int Start(IEnumerable<ConvertJob> jobs)
    {
        int blocked = 0;
        foreach (var j in jobs.Where(j => j.CanStart).ToList())
        {
            ValidateName(j);
            if (j.HasNameError) { blocked++; continue; }
            j.Status = ConvertJobStatus.Queued;
            j.ResultText = j.ResultDetail = "";
            j.Percent = 0;
        }
        if (blocked > 0) StatusMessage = $"⚠ {(blocked == 1 ? "1 file non è partito" : $"{blocked} file non sono partiti")}: correggi il nome nella colonna «Nome finale».";
        UpdateStats();
        Pump();
        return blocked;
    }

    /// <summary>⚡ Forza: parte subito, anche se un'altra conversione è in corso; in pausa, riprende.</summary>
    public void Force(IEnumerable<ConvertJob> jobs)
    {
        foreach (var j in jobs.ToList())
        {
            if (j.IsPaused) { Resume(new[] { j }); continue; }
            if (!j.CanForce) continue;
            ValidateName(j);
            if (j.HasNameError) { StatusMessage = $"⚠ «{j.FileName}»: {j.NameError}"; continue; }
            j.IsForced = true;
            j.Status = ConvertJobStatus.Queued;
            _ = RunForcedAsync(j);
        }
        UpdateStats();
    }

    private async Task RunForcedAsync(ConvertJob job)
    {
        try { await RunJobAsync(job, forced: true); }
        catch (Exception ex) { _logger.LogError(ex, "[CONVERTI] Errore nel file forzato"); }
    }

    /// <summary>⏸: ffmpeg sospeso, trasferimenti fermi; riprende dallo stesso punto.</summary>
    public void Pause(IEnumerable<ConvertJob> jobs)
    {
        foreach (var j in jobs.Where(j => j.CanPause).ToList())
        {
            j.Gate.Pause();
            j.Status = ConvertJobStatus.Paused;
        }
        UpdateStats();
    }

    public void Resume(IEnumerable<ConvertJob> jobs)
    {
        foreach (var j in jobs.Where(j => j.CanResume).ToList())
        {
            j.Status = ConvertJobStatus.Running;
            j.Gate.Resume();
        }
        UpdateStats();
    }

    /// <summary>⏹: in coda torna "Pronto"; in corso si ferma (l'originale non viene toccato).</summary>
    public void Stop(IEnumerable<ConvertJob> jobs)
    {
        foreach (var j in jobs.Where(j => j.CanStop).ToList())
        {
            if (j.Status == ConvertJobStatus.Queued && j.Cancellation == null)
            {
                j.Status = ConvertJobStatus.Ready;
                j.IsForced = false;
                continue;
            }
            try { j.Cancellation?.Cancel(); } catch { }
            j.Gate.Resume();
            j.StageText = "Arresto…";
        }
        UpdateStats();
    }

    /// <summary>Toglie dalla lista; quelli in corso no (vanno prima fermati). Restituisce quanti non sono stati tolti.</summary>
    public int Remove(IEnumerable<ConvertJob> jobs)
    {
        int blocked = 0;
        foreach (var j in jobs.ToList())
        {
            if (!j.CanRemove || j.Cancellation != null) { blocked++; continue; }
            j.PropertyChanged -= OnJobPropertyChanged;
            Jobs.Remove(j);
        }
        return blocked;
    }

    // ------------------------------------------------------------ comandi globali

    [RelayCommand]
    private void StartAll()
    {
        if (IsPaused) IsPaused = false;
        Start(Jobs.Where(j => j.CanStart));
    }

    [RelayCommand]
    private void TogglePauseAll()
    {
        IsPaused = !IsPaused;
        if (IsPaused) Pause(Jobs);
        else
        {
            Resume(Jobs);
            Pump();
        }
    }

    [RelayCommand]
    private void StopAll()
    {
        IsPaused = false;
        Stop(Jobs);
    }

    [RelayCommand]
    private void ClearFinished()
    {
        foreach (var j in Jobs.Where(j => j.IsFinished || j.IsStopped).ToList()) Remove(new[] { j });
    }

    /// <summary>Toglie dalla lista i file in coda e quelli ancora da avviare (fermati compresi).</summary>
    [RelayCommand]
    private void RemoveWaiting()
    {
        var waiting = Jobs.Where(j => j.Status is ConvertJobStatus.Queued or ConvertJobStatus.Ready or ConvertJobStatus.Stopped && j.Cancellation == null).ToList();
        Remove(waiting);
        StatusMessage = waiting.Count == 0 ? "Nessun file in coda o da avviare." : $"✅ Tolti dalla lista {waiting.Count} file in coda o da avviare.";
        UpdateStats();
    }

    /// <summary>Svuota la lista: restano solo i file in corso o in pausa (vanno prima fermati).</summary>
    [RelayCommand]
    private void RemoveAll()
    {
        int blocked = Remove(Jobs.ToList());
        StatusMessage = blocked == 0
            ? "✅ Lista svuotata."
            : $"⚠ Lista svuotata, tranne {(blocked == 1 ? "1 file in corso o in pausa" : $"{blocked} file in corso o in pausa")}: fermali prima di toglierli.";
        UpdateStats();
    }

    [RelayCommand]
    private void ClearDone()
    {
        foreach (var j in Jobs.Where(j => j.IsDone).ToList()) Remove(new[] { j });
    }

    // ------------------------------------------------------------ riepilogo

    private void OnJobsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasJobs));
        UpdateStats();
    }

    private void UpdateStats()
    {
        int ready = Jobs.Count(j => j.Status is ConvertJobStatus.Ready or ConvertJobStatus.Stopped);
        int queued = Jobs.Count(j => j.Status == ConvertJobStatus.Queued);
        int running = Jobs.Count(j => j.IsWorking);
        int paused = Jobs.Count(j => j.IsPaused);
        int done = Jobs.Count(j => j.Status == ConvertJobStatus.Done);
        int skipped = Jobs.Count(j => j.Status == ConvertJobStatus.Skipped);
        int failed = Jobs.Count(j => j.IsFailed);
        var parts = new List<string>();
        if (running > 0) parts.Add($"{running} in corso");
        if (paused > 0) parts.Add($"{paused} in pausa");
        if (queued > 0) parts.Add($"{queued} in coda");
        if (ready > 0) parts.Add($"{ready} da avviare");
        if (done > 0) parts.Add($"{done} completati");
        if (skipped > 0) parts.Add($"{skipped} già a posto");
        if (failed > 0) parts.Add($"{failed} non riusciti");
        long saved = Jobs.Where(j => j.Status == ConvertJobStatus.Done && j.SizeAfter > 0 && j.Preset.ProducesVideo)
                         .Sum(j => j.SizeBefore - j.SizeAfter);
        if (saved > 0) parts.Add($"{SftpRemoteEntry.FormatSize(saved)} risparmiati");
        QueueStats = parts.Count == 0 ? "Lista vuota" : string.Join(" · ", parts);
        // Niente più in corso, in pausa o in coda: la pausa generale non resta attiva di nascosto
        // (altrimenti un file avviato poi con ▶ non partirebbe)
        if (IsPaused && !CanTogglePauseAll) IsPaused = false;
        OnPropertyChanged(nameof(CanTogglePauseAll));
        OnPropertyChanged(nameof(HasActiveJobs));
        OnPropertyChanged(nameof(HasStartable));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(HasFailures));
    }
}
