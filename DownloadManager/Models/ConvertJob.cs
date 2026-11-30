using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DownloadManager.Services.Conversion;

namespace DownloadManager.Models;

/// <summary>
/// Stato di un file della coda. Ready = aggiunto ma non avviato (si avvia con ▶ o "Avvia tutti");
/// Stopped = fermato dall'utente (si può riavviare).
/// </summary>
public enum ConvertJobStatus { Ready, Queued, Running, Paused, Done, Skipped, Failed, Stopped }

/// <summary>Un file nella coda della tab "Converti" (sul PC o su un server).</summary>
public partial class ConvertJob : ObservableObject
{
    public int Id { get; init; }
    /// <summary>Percorso del file: del PC (con "\") o del server (con "/").</summary>
    public required string SourcePath { get; init; }
    /// <summary>Server del file; null = file del PC.</summary>
    public SftpConfig? Server { get; init; }
    /// <summary>Scelte al momento dell'aggiunta (traccia e nome si aggiungono all'avvio, vedi <see cref="EffectiveOptions"/>).</summary>
    public required ConvertOptions Options { get; init; }
    public long SizeBefore { get; init; }

    public bool IsRemote => Server != null;
    public string FileName => SourcePath[(SourcePath.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];
    public string Folder => SourcePath.LastIndexOfAny(new[] { '/', '\\' }) is var i and > 0 ? SourcePath[..i] : (IsRemote ? "/" : "");
    public string WhereText => Server?.Name ?? "PC";
    public string WhereTip => IsRemote ? $"{Server!.Name} ({Server.Host})\n{Folder}" : Folder;
    public string PresetText => ConvertPresetOption.ShortName(Options.Preset);
    public ConvertPresetOption Preset => ConvertPresetOption.For(Options.Preset);
    public string PresetTip
    {
        get
        {
            var parts = new List<string> { Preset.Title };
            if (Preset.UsesEncoder) parts.Add(Options.Encoder == ConvertEncoder.Gpu ? "Codifica: scheda video" : "Codifica: processore");
            if (Preset.ShowsAudioFormat) parts.Add("Formato: " + ConvertPresetOption.AudioFormatName(Options.AudioFormat));
            if (Preset.CanReplace) parts.Add(Options.EffectiveReplace ? "Sostituisce l'originale" : "Nuovo file accanto all'originale");
            return string.Join("\n", parts);
        }
    }

    /// <summary>Opzioni con cui parte la conversione: quelle dell'aggiunta più traccia e nome scelti nella riga.</summary>
    public ConvertOptions EffectiveOptions => Options with
    {
        Track = SelectedTrack is { InternalIndex: null, External: null, All: false } ? null : SelectedTrack,
        OutputStem = string.IsNullOrWhiteSpace(OutputStem) ? null : OutputStem.Trim()
    };

    // ------------------------------------------------------------ stato

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(IsActive), nameof(IsDone), nameof(IsFailed), nameof(IsStopped),
        nameof(IsQueued), nameof(IsFinished), nameof(IsPaused), nameof(CanStart), nameof(CanPause), nameof(CanResume),
        nameof(CanStop), nameof(CanForce), nameof(CanRemove), nameof(CanEdit), nameof(IsWorking))]
    private ConvertJobStatus _status = ConvertJobStatus.Ready;

    /// <summary>Fase in corso ("Download 45%", "Conversione 37%"…).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StatusText))] private string _stageText = "";
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _resultText = "";
    [ObservableProperty] private string _resultDetail = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SizeText))] private long _sizeAfter;
    /// <summary>File creati (per "Apri cartella").</summary>
    [ObservableProperty] private IReadOnlyList<string> _outputs = Array.Empty<string>();
    /// <summary>Avviato con "Forza": parte subito, senza aspettare gli altri.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanForce), nameof(StatusText))] private bool _isForced;

    public CancellationTokenSource? Cancellation { get; set; }
    public PauseGate Gate { get; } = new();

    public bool IsActive => Status is ConvertJobStatus.Running or ConvertJobStatus.Paused;
    public bool IsWorking => Status == ConvertJobStatus.Running;
    public bool IsPaused => Status == ConvertJobStatus.Paused;
    public bool IsQueued => Status is ConvertJobStatus.Queued or ConvertJobStatus.Ready;
    public bool IsDone => Status is ConvertJobStatus.Done or ConvertJobStatus.Skipped;
    public bool IsFailed => Status == ConvertJobStatus.Failed;
    public bool IsStopped => Status == ConvertJobStatus.Stopped;
    public bool IsFinished => Status is ConvertJobStatus.Done or ConvertJobStatus.Skipped or ConvertJobStatus.Failed;

    public bool CanStart => Status is ConvertJobStatus.Ready or ConvertJobStatus.Failed or ConvertJobStatus.Stopped;
    public bool CanPause => Status == ConvertJobStatus.Running;
    public bool CanResume => Status == ConvertJobStatus.Paused;
    public bool CanStop => Status is ConvertJobStatus.Queued or ConvertJobStatus.Running or ConvertJobStatus.Paused;
    public bool CanForce => !IsForced && Status is ConvertJobStatus.Ready or ConvertJobStatus.Queued or ConvertJobStatus.Failed or ConvertJobStatus.Stopped;
    public bool CanRemove => !IsActive;
    public bool CanEdit => Status is ConvertJobStatus.Ready or ConvertJobStatus.Queued or ConvertJobStatus.Failed or ConvertJobStatus.Stopped;

    public string StatusText => Status switch
    {
        ConvertJobStatus.Ready => "Pronto",
        ConvertJobStatus.Queued => "In coda",
        ConvertJobStatus.Running => (IsForced ? "⚡ " : "") + (string.IsNullOrEmpty(StageText) ? "In corso" : StageText),
        ConvertJobStatus.Paused => "In pausa" + (string.IsNullOrEmpty(StageText) ? "" : $" · {StageText}"),
        ConvertJobStatus.Done => "Completato",
        ConvertJobStatus.Skipped => "Saltato",
        ConvertJobStatus.Failed => "Non riuscito",
        ConvertJobStatus.Stopped => "Fermato",
        _ => ""
    };

    public string SizeText => SizeAfter > 0 && SizeBefore > 0 && SizeAfter != SizeBefore
        ? $"{SftpRemoteEntry.FormatSize(SizeBefore)} → {SftpRemoteEntry.FormatSize(SizeAfter)}"
        : SizeBefore > 0 ? SftpRemoteEntry.FormatSize(SizeBefore) : "-";

    // ------------------------------------------------------------ nome del file convertito

    /// <summary>Nome del file convertito, senza estensione (lo propone l'app, l'utente lo può cambiare).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(OutputPreview))] private string _outputStem = "";
    /// <summary>Nome proposto dall'app: finché l'utente non lo cambia, segue il suffisso scelto in alto.</summary>
    public string SuggestedStem { get; set; } = "";
    /// <summary>Perché il nome non va bene (vuoto = va bene). Con un errore il file non parte.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasNameError), nameof(NameTip))] private string _nameError = "";
    public bool HasNameError => NameError.Length > 0;

    /// <summary>Estensione prevista ("…ita.srt" per i file di una traccia ciascuno).</summary>
    public string OutputExtension => ExpectedExtension(Options, Path.GetExtension(SourcePath), SelectedTrack);
    public string OutputPreview => OutputStem + OutputExtension;
    public string NameTip => HasNameError ? NameError : $"Nome del file convertito: {OutputPreview}";

    public static string ExpectedExtension(ConvertOptions o, string sourceExt, TrackChoice? track) => o.Preset switch
    {
        ConvertPreset.MkvRemux => ".mkv",
        ConvertPreset.WebM => ".webm",
        ConvertPreset.AviXvid => ".avi",
        ConvertPreset.SubtitlesSrt => ".‹lingua›.srt",
        ConvertPreset.EmbedSubtitles => sourceExt.ToLowerInvariant() is ".mp4" or ".m4v" ? ".mp4" : ".mkv",
        ConvertPreset.ExtractAudio => (track?.All == true ? ".‹lingua›" : "") + o.AudioFormat switch
        {
            AudioExtractFormat.M4a => ".m4a",
            AudioExtractFormat.Flac => ".flac",
            AudioExtractFormat.Wav => ".wav",
            AudioExtractFormat.Original => ".mka",
            _ => ".mp3"
        },
        _ => ".mp4"
    };

    // ------------------------------------------------------------ traccia (audio da estrarre, sottotitolo)

    public ObservableCollection<TrackChoice> TrackChoices { get; } = new();
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(OutputPreview), nameof(OutputExtension))] private TrackChoice? _selectedTrack;
    /// <summary>Tracce in lettura (dopo l'aggiunta).</summary>
    [ObservableProperty] private bool _isInspecting;
    /// <summary>Nota sotto la scelta (es. "Nessun sottotitolo trovato: scegline uno").</summary>
    [ObservableProperty] private string _trackHint = "";
    public bool NeedsTrack => Preset.NeedsTrackChoice;
    public bool CanPickSubtitleFile => Options.Preset is ConvertPreset.EmbedSubtitles or ConvertPreset.BurnSubtitles;
}
