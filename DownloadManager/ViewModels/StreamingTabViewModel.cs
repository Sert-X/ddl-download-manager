using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DownloadManager.Models;
using DownloadManager.Persistence;
using DownloadManager.Services.Download;
using DownloadManager.Services.Streaming.Cb01;
using DownloadManager.Services.Streaming.Loonex;
using DownloadManager.Services.Streaming.StreamingCommunity;
using Microsoft.Extensions.Logging;
using System.IO;
using System.Net.Http;
using Avalonia.Media.Imaging;

namespace DownloadManager.ViewModels;

public partial class StreamingTabViewModel : ViewModelBase
{
    private readonly IStreamingCommunityService _service;
    private readonly ICb01Service _cb01;
    private readonly ILoonexService _loonex;
    private readonly DownloadQueueService _queueService;
    private readonly FileNameBuilder _fileNameBuilder;
    private readonly SettingsService _settings;
    private readonly SharedState _shared;
    private readonly ILogger<StreamingTabViewModel> _logger;
    private readonly ObservableCollection<DownloadItem> _downloads = new();
    private CancellationTokenSource? _batchCts;
    private int _searchSeq, _seasonsSeq, _episodesSeq, _qualitiesSeq;

    // ============================================================
    //  RIQUADRI VUOTI E "PULISCI"
    // ============================================================

    /// <summary>Ultima ricerca senza risultati (per dire "nessun risultato per ..."). null = nessuna.</summary>
    private string? _emptySearchTerm;

    public bool ShowResultsPlaceholder => SearchResults.Count == 0 && !IsLoadingSearchResults;
    public string ResultsPlaceholderTitle => _emptySearchTerm != null ? "Nessun risultato" : "Cerca un film o una serie";
    public string ResultsPlaceholderText => _emptySearchTerm != null
        ? $"Nessun film o serie trovato per «{_emptySearchTerm}». Prova con un titolo diverso (anche in inglese o giapponese) oppure con un altro sito dal menu a sinistra della ricerca."
        : "Scrivi il titolo qui sopra e premi Cerca (o Invio): i risultati compaiono qui con la locandina. Doppio clic su un risultato, o «Analizza», per vederne stagioni, episodi e qualità.";

    private void NotifyPlaceholders()
    {
        OnPropertyChanged(nameof(ShowResultsPlaceholder));
        OnPropertyChanged(nameof(ResultsPlaceholderTitle));
        OnPropertyChanged(nameof(ResultsPlaceholderText));
        OnPropertyChanged(nameof(ShowDetailPlaceholder));
    }

    partial void OnIsLoadingSearchResultsChanged(bool value) => NotifyPlaceholders();

    /// <summary>
    /// Torna come all'apertura dell'app: risultati, dettaglio e campo di ricerca vuoti. Ricerche
    /// e caricamenti in corso vengono fermati (i loro risultati non ricompaiono); i download in
    /// coda e quelli in corso continuano.
    /// </summary>
    [RelayCommand]
    private void ClearAll()
    {
        // Le operazioni in corso diventano "superate": i loro risultati verranno ignorati
        _searchSeq++;
        IsLoadingSearchResults = false;
        ClearSearchResults();
        SelectedResult = null;
        ClearDetailContent();
        _emptySearchTerm = null;
        SearchQuery = string.Empty;
        NotifyPlaceholders();
        StatusMessage = "Cerca un film o una serie TV per iniziare.";
    }

    /// <summary>Dettaglio vuoto: invito a scegliere un risultato.</summary>
    public bool ShowDetailPlaceholder => !HasSelectedResult && !IsLoadingEpisodes;


    private const string CategoryName = "streaming";

    // ============================================================
    //  PROPERTY RICERCA
    // ============================================================

    // === Provider selector ===
    public string[] AvailableProviders { get; } = ["StreamingCommunity", "CB01", "Loonex"];
    [ObservableProperty] private string _selectedProvider = "StreamingCommunity";
    public bool IsCb01 => SelectedProvider == "CB01";
    public bool IsLoonex => SelectedProvider == "Loonex";

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _statusMessage = "Provider StreamingCommunity selezionato. Cerca un film o una serie TV per iniziare.";
    [ObservableProperty] private ObservableCollection<MovieSearchResult> _searchResults = new();
    [ObservableProperty] private MovieSearchResult? _selectedResult;
    [ObservableProperty] private ObservableCollection<Season> _seasons = new();
    [ObservableProperty] private Season? _selectedSeason;

    /// <summary>
    /// Loonex: serie diverse nella stessa pagina (es. Ben 10 (2005), Ben 10 Omniverse). Si sceglie
    /// prima la serie, poi la stagione tra le sue (<see cref="VisibleSeasons"/>).
    /// </summary>
    public ObservableCollection<string> SeasonGroups { get; } = new();
    [ObservableProperty] private string? _selectedSeasonGroup;
    /// <summary>Stagioni nel menu: quelle della serie scelta, oppure tutte.</summary>
    public ObservableCollection<Season> VisibleSeasons { get; } = new();
    public bool HasSeasonGroups => SeasonGroups.Count > 1;
    public string DownloadAllText => HasSeasonGroups && SelectedSeasonGroup is { Length: > 0 } g
        ? $"Scarica tutta «{g}»" : "Scarica tutta la serie";

    /// <summary>Nome della serie a cui appartiene la stagione nel menu "Serie" (quella del titolo se vuoto).</summary>
    private string GroupLabel(Season s) => s.GroupTitle.Length > 0 ? s.GroupTitle : (SelectedResult?.Title ?? "Serie");

    private void RebuildSeasonGroups()
    {
        SeasonGroups.Clear();
        if (IsLoonex)
            foreach (var g in Seasons.Select(GroupLabel).Distinct()) SeasonGroups.Add(g);
        OnPropertyChanged(nameof(HasSeasonGroups));

        if (HasSeasonGroups)
        {
            // Imposta anche VisibleSeasons e la stagione scelta
            if (SelectedSeasonGroup == SeasonGroups[0]) OnSelectedSeasonGroupChanged(SeasonGroups[0]);
            else SelectedSeasonGroup = SeasonGroups[0];
        }
        else
        {
            SelectedSeasonGroup = null;
            VisibleSeasons.Clear();
            foreach (var s in Seasons) VisibleSeasons.Add(s);
            SelectedSeason = VisibleSeasons.FirstOrDefault();
        }
        OnPropertyChanged(nameof(DownloadAllText));
    }

    partial void OnSelectedSeasonGroupChanged(string? value)
    {
        OnPropertyChanged(nameof(DownloadAllText));
        if (value == null || !HasSeasonGroups) return;
        VisibleSeasons.Clear();
        foreach (var s in Seasons.Where(s => GroupLabel(s) == value)) VisibleSeasons.Add(s);
        SelectedSeason = VisibleSeasons.FirstOrDefault();
    }

    /// <summary>Riquadro "Qualità": Loonex e CB01 scaricano sempre il flusso migliore, senza scelta.</summary>
    public bool ShowQualityPicker => !IsCb01 && !IsLoonex;
    [ObservableProperty] private ObservableCollection<StreamingEpisode> _episodes = new();
    [ObservableProperty] private bool _isQualitiesLoading;
    [ObservableProperty] private bool _isLoadingSearchResults;
    [ObservableProperty] private bool _isLoadingEpisodes;
    [ObservableProperty] private bool _isBatchActive;

    // === Due pattern separati per Film e Serie ===
    [ObservableProperty] private string _movieNamingPattern = "{Series} ({Anno})";
    [ObservableProperty] private string _seriesNamingPattern = "{Episode}";
    [ObservableProperty] private string _cb01MovieNamingPattern = "{OriginalFileName}";
    [ObservableProperty] private string _cb01SeriesNamingPattern = "{OriginalFileName}";
    [ObservableProperty] private string _loonexMovieNamingPattern = "{Series}";
    [ObservableProperty] private string _loonexSeriesNamingPattern = "{Series} S{Season:D2}E{Episode:D2}";

    /// <summary>Pattern del provider scelto (il nome file si calcola all'accodamento).</summary>
    private string PatternFor(string providerKey, bool isSeries) => providerKey switch
    {
        "CB01" => isSeries ? Cb01SeriesNamingPattern : Cb01MovieNamingPattern,
        "Loonex" => isSeries ? LoonexSeriesNamingPattern : LoonexMovieNamingPattern,
        _ => isSeries ? SeriesNamingPattern : MovieNamingPattern,
    };
    [ObservableProperty] private string _seasonFolderPattern = "Stagione {number}";

    [ObservableProperty] private ObservableCollection<VideoQuality> _availableQualities = new();

    // === Tracce audio / sottotitoli trovate dall'analisi ===
    public ObservableCollection<MediaTrack> AudioTracks { get; } = new();
    public ObservableCollection<MediaTrack> SubtitleTracks { get; } = new();
    [ObservableProperty] private bool _burnSubtitles;
    [ObservableProperty] private int _concurrentFragments = 24;

    public bool HasAudioTracks => AudioTracks.Count > 0;
    public bool HasSubtitleTracks => SubtitleTracks.Count > 0;

    public string AudioSelectionText
    {
        get
        {
            var sel = AudioTracks.Where(t => t.IsSelected).Select(t => t.DisplayName).ToList();
            return sel.Count == 0 ? "Automatico (italiano)" : string.Join(", ", sel);
        }
    }

    public string SubtitleSelectionText
    {
        get
        {
            var sel = SubtitleTracks.Where(t => t.IsSelected).Select(t => t.DisplayName).ToList();
            return sel.Count == 0 ? "Nessuno" : string.Join(", ", sel);
        }
    }
    [ObservableProperty] private VideoQuality? _selectedQuality;

    [ObservableProperty] private int _maxConcurrency = 1;

    // ============================================================
    //  COLLEZIONI
    // ============================================================

    public ObservableCollection<string> SearchHistory { get; } = new();
    public ObservableCollection<SeriesGroup> SeriesGroups { get; } = new();
    public ObservableCollection<DownloadItem> RecentDownloads => _downloads;

    public string[] MovieNamingPresets { get; } = new[]
    {
        "{Series} ({Anno})",
        "{Series}",
        "{OriginalFileName}"
    };

    public string[] SeriesNamingPresets { get; } = new[]
    {
        "{Episode}",
        "{Episode:D2}",
        "{Episode:D3}",
        "{Series} - {Episode:D3}",
        "{Series} S{Season:D2}E{Episode:D2}",
        "{OriginalFileName}"
    };

    // ============================================================
    //  COMPUTED
    // ============================================================

    public string SearchResultsCountText => SearchResults.Count == 0 && _allSearchResults.Count == 0 ? ""
        : SearchResults.Count == _allSearchResults.Count ? $"({SearchResults.Count} risultati)"
        : $"({SearchResults.Count} di {_allSearchResults.Count} risultati)";
    public string EpisodesCountText => Episodes.Count == 0 ? "" : $"{Episodes.Count} episodi";
    public string EpisodesSelectedCountText => Episodes.Count == 0 ? "" : $"{Episodes.Count(e => e.IsSelected)} selezionati";
    public string SelectedResultName => SelectedResult?.Title ?? string.Empty;
    public bool HasSelectedResult => SelectedResult != null;
    public bool IsSelectedResultSeries => SelectedResult?.IsSeries == true;
    public bool IsSelectedResultMovie => SelectedResult != null && !SelectedResult.IsSeries;

    // === Conversione a fine download (CB01) ===
    public IReadOnlyList<VideoConversionOption> ConversionOptions => VideoConversionOption.All;

    /// <summary>Scelta per i prossimi download: parte dalla predefinita, si può cambiare ogni volta.</summary>
    [ObservableProperty] private VideoConversionOption _selectedConversion = VideoConversionOption.All[0];

    /// <summary>Scelta predefinita dell'utente (impostazioni).</summary>
    public VideoConversionOption DefaultConversion
    {
        get => VideoConversionOption.For(_settings.Current.DefaultVideoConversion);
        set
        {
            if (value == null) return;
            _settings.Current.DefaultVideoConversion = value.Mode;
            _settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSelectedConversionDefault));
            SelectedConversion = value;
        }
    }

    public bool IsSelectedConversionDefault => SelectedConversion?.Mode == _settings.Current.DefaultVideoConversion;
    partial void OnSelectedConversionChanged(VideoConversionOption value) => OnPropertyChanged(nameof(IsSelectedConversionDefault));

    [RelayCommand]
    private void MakeConversionDefault()
    {
        if (SelectedConversion != null) DefaultConversion = SelectedConversion;
        StatusMessage = $"Conversione predefinita: {SelectedConversion?.Title}.";
    }

    // === Riquadro dettaglio del film ===
    public string SelectedResultYear => SelectedResult?.Year ?? "";
    public bool SelectedResultIsSubIta => SelectedResult?.IsSubIta == true;
    public bool HasSelectedResultYear => !string.IsNullOrWhiteSpace(SelectedResult?.Year);
    public string ProviderDisplayName => IsCb01 ? "CB01 · Maxstream" : IsLoonex ? "Loonex · Cartoni" : "StreamingCommunity";
    /// <summary>Trama, se il provider la fornisce (CB01 mette solo "Film"/"Serie TV": non conta).</summary>
    public string SelectedResultDescription =>
        SelectedResult?.Description is { } d && d.Trim().Length > 12 ? d.Trim() : "";
    public bool HasSelectedResultDescription => SelectedResultDescription.Length > 0;
    [ObservableProperty] private string _detailFileName = "";
    [ObservableProperty] private string _detailFolder = "";
    public string DetailFileLabel => IsSelectedResultSeries ? "Esempio file" : "File";
    public string SeasonsCountText => HasSeasonGroups
        ? $"{SeasonGroups.Count} serie · {Seasons.Count} stagioni"
        : Seasons.Count switch { 0 => "", 1 => "1 stagione", var n => $"{n} stagioni" };
    public bool HasSeasonsCount => Seasons.Count > 0;
    public string SeasonEpisodesText => SelectedSeason == null || Episodes.Count == 0
        ? "" : SelectedSeason.IsFilm ? "Film" : $"Stagione {SelectedSeason.Number} · {Episodes.Count} episodi";
    public bool HasSeasonEpisodes => SeasonEpisodesText.Length > 0;
    public bool HasSelectedEpisodes => Episodes.Any(e => e.IsSelected);
    public string SeriesDetailHint => IsLoadingEpisodes
        ? "Caricamento di stagioni ed episodi..."
        : IsQualitiesLoading ? "Analisi delle qualità e delle tracce in corso..."
        : Episodes.Count == 0 ? "Fai doppio clic sulla serie a sinistra per caricare stagioni ed episodi."
        : "Scegli la stagione in alto, spunta gli episodi e premi \"Scarica selezionati\" (oppure stagione o serie intera).";
    public string MovieReadyHint => IsCb01
        ? (IsLoadingEpisodes ? "Analisi del post in corso..." : "Il link migliore (HD/SD) viene scelto al via del download.")
        : IsLoonex
        ? (IsLoadingEpisodes ? "Analisi in corso..." : "Pronto: il video viene estratto al via del download.")
        : (IsQualitiesLoading ? "Analisi delle qualità e delle tracce in corso..."
           : AvailableQualities.Count > 0 ? "Pronto: scegli qualità, audio e sottotitoli qui sopra."
           : "Fai doppio clic sul film a sinistra per analizzarlo.");

    /// <summary>Cartella e nome file che avrà il film (o il primo episodio della stagione scelta).</summary>
    private void UpdateMoviePreview()
    {
        OnPropertyChanged(nameof(DetailFileLabel));
        OnPropertyChanged(nameof(SeasonsCountText));
        OnPropertyChanged(nameof(HasSeasonsCount));
        OnPropertyChanged(nameof(SeasonEpisodesText));
        OnPropertyChanged(nameof(HasSeasonEpisodes));
        OnPropertyChanged(nameof(SeriesDetailHint));

        var m = SelectedResult;
        if (m == null) { DetailFileName = ""; DetailFolder = ""; return; }
        try
        {
            bool series = m.IsSeries;
            var pattern = PatternFor(SelectedProvider, series);
            var firstEp = series ? Episodes.FirstOrDefault() : null;
            var epTitle = series ? (firstEp?.Title is { Length: > 0 } t ? t : "Episodio 1") : m.Title;
            var probe = new DownloadItem
            {
                SeriesName = series && SelectedSeason != null ? QueueGroupName(m, SelectedSeason) : m.Title,
                EpisodeNumber = int.TryParse(firstEp?.Number, out var n0) ? n0 : 1, EpisodeTitle = epTitle, Year = m.Year ?? "",
                SeasonNumber = series ? (SelectedSeason?.Number ?? 1) : 0,
                Category = CategoryName, IsSeries = series, ProviderKey = IsCb01 ? "CB01" : "StreamingCommunity"
            };
            var path = _fileNameBuilder.BuildDestinationPath(probe, "https://placeholder/video.mp4", epTitle, patternOverride: pattern);
            DetailFolder = Path.GetDirectoryName(path) ?? "";
            DetailFileName = IsCb01 && pattern.Contains("{OriginalFileName}")
                ? "nome originale del file su Maxstream (noto al via)"
                : Path.GetFileName(path);
        }
        catch { DetailFileName = ""; DetailFolder = ""; }
    }

    private void NotifyMovieCard()
    {
        OnPropertyChanged(nameof(SelectedResultYear));
        OnPropertyChanged(nameof(SelectedResultIsSubIta));
        OnPropertyChanged(nameof(HasSelectedResultYear));
        OnPropertyChanged(nameof(SelectedResultDescription));
        OnPropertyChanged(nameof(HasSelectedResultDescription));
        OnPropertyChanged(nameof(ProviderDisplayName));
        OnPropertyChanged(nameof(MovieReadyHint));
        OnPropertyChanged(nameof(SeriesDetailHint));
        UpdateMoviePreview();
    }
    public bool HasSeasons => Seasons.Count > 0;
    /// <summary>Ci sono sia stagioni in italiano sia sottotitolate: due pulsanti "Scarica tutta la serie".</summary>
    public bool HasItaAndSubSeasons => Seasons.Any(s => s.IsSubVariant) && Seasons.Any(s => !s.IsSubVariant);
    public bool HasFailedStreamingItems =>
        _queueService.AllItems.Any(i =>
            i.Category == CategoryName &&
            i.Status == DownloadStatus.Failed);

    public bool HasActiveStreamingItems =>
        _queueService.AllItems.Any(i =>
            i.Category == CategoryName &&
            (i.Status == DownloadStatus.Downloading ||
            i.Status == DownloadStatus.Pending ||
            i.Status == DownloadStatus.Paused));

    public bool ShowStreamingRed => HasFailedStreamingItems;

    public bool ShowStreamingYellow => HasActiveStreamingItems && !HasFailedStreamingItems;

    public bool ShowStreamingGreen => !HasActiveStreamingItems && !HasFailedStreamingItems;
    /// <summary>
    /// True solo quando l'analisi qualità è finita CON SUCCESSO
    /// (almeno un elemento in AvailableQualities). Blocca il pulsante
    /// "Scarica film" sia durante il caricamento sia in caso di errore.
    /// </summary>
    public bool CanDownloadMovie => IsCb01 || IsLoonex
        ? (HasSelectedResult && !IsLoadingEpisodes)
        : (!IsQualitiesLoading && AvailableQualities.Count > 0);

    // === Cartella base: usa settings streaming separati ===
    public string BaseDownloadFolder
    {
        get => _settings.Current.StreamingBaseDownloadFolder;
        set
        {
            _settings.Current.StreamingBaseDownloadFolder = value;
            _settings.Save();
            OnPropertyChanged();
            UpdateMoviePreview();
        }
    }

    public bool CreateSeriesFolder
    {
        get => _settings.Current.StreamingCreateSeriesFolder;
        set
        {
            _settings.Current.StreamingCreateSeriesFolder = value;
            _settings.Save();
            OnPropertyChanged();
            UpdateMoviePreview();
        }
    }

    // === Anteprime separate ===
    public string MoviePatternPreview
    {
        get
        {
            try
            {
                var preview = FileNameBuilder.ApplyPattern(
                    MovieNamingPattern, "Nome Film", 1, "Titolo", "file", year: "2024");
                return preview + ".mp4";
            }
            catch { return "(pattern non valido)"; }
        }
    }

    public string SeriesPatternPreview
    {
        get
        {
            try
            {
                var preview = FileNameBuilder.ApplyPattern(
                    SeriesNamingPattern, "Nome Serie", 5, "Titolo Ep", "file", season: 1);
                return preview + ".mp4";
            }
            catch { return "(pattern non valido)"; }
        }
    }

    // Anteprime CB01: {OriginalFileName} è il nome reale del file su Maxstream
    public string Cb01MoviePatternPreview => SafePreview(() => FileNameBuilder.ApplyPattern(
        Cb01MovieNamingPattern, "Nome Film", 1, "Titolo", "Nome.Film.2024.1080p.WEBDL", year: "2024") + ".mkv");

    public string Cb01SeriesPatternPreview => SafePreview(() => FileNameBuilder.ApplyPattern(
        Cb01SeriesNamingPattern, "Nome Serie", 5, "Episodio 5", "Nome.Serie.01x05.Titolo", season: 1) + ".mp4");

    // Anteprime Loonex: niente anno; gli episodi hanno sempre stagione e numero (1x05)
    public string LoonexMoviePatternPreview => SafePreview(() => FileNameBuilder.ApplyPattern(
        LoonexMovieNamingPattern, "Nome Film", 1, "Nome Film", "file") + ".mp4");

    public string LoonexSeriesPatternPreview => SafePreview(() => FileNameBuilder.ApplyPattern(
        LoonexSeriesNamingPattern, "Nome Serie", 5, "Episodio 1x05", "file", season: 1) + ".mp4");

    private static string SafePreview(Func<string> build)
    {
        try { return build(); } catch { return "(pattern non valido)"; }
    }

    public string SeasonFolderPreview
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SeasonFolderPattern))
                return "(nessuna sottocartella)";
            try
            {
                return SeasonFolderPattern
                    .Replace("{number:D2}", "01")
                    .Replace("{number:D3}", "001")
                    .Replace("{number}", "1");
            }
            catch { return "(pattern non valido)"; }
        }
    }

    public string GlobalSpeedText
    {
        get
        {
            double speed = _queueService.AllItems
                .Where(i => i.Category == CategoryName)
                .Sum(i => i.SpeedBytesPerSecond);
            return speed > 0 ? $"{speed / 1024 / 1024:F2} MB/s" : "-";
        }
    }

    public string GlobalSizeText
    {
        get
        {
            long total = _queueService.AllItems.Where(i => i.Category == CategoryName).Sum(i => i.TotalBytes);
            long done = _queueService.AllItems.Where(i => i.Category == CategoryName).Sum(i => i.DownloadedBytes);
            return total > 0 ? $"{done / 1024.0 / 1024 / 1024:F2} / {total / 1024.0 / 1024 / 1024:F2} GB" : "-";
        }
    }

    public string GlobalEtaText
    {
        get
        {
            double totalSpeed = _queueService.AllItems.Where(i => i.Category == CategoryName).Sum(i => i.SpeedBytesPerSecond);
            if (totalSpeed <= 0) return "-";
            long totalBytes = _queueService.AllItems.Where(i => i.Category == CategoryName).Sum(i => i.TotalBytes);
            long downloaded = _queueService.AllItems.Where(i => i.Category == CategoryName).Sum(i => i.DownloadedBytes);
            long remaining = totalBytes - downloaded;
            if (remaining <= 0) return "0s";
            var s = remaining / totalSpeed;
            if (s < 60) return $"{(int)s}s";
            if (s < 3600) return $"{(int)(s / 60)}m {(int)(s % 60)}s";
            return $"{(int)(s / 3600)}h {(int)((s % 3600) / 60)}m";
        }
    }

    public string SeriesSummaryText
    {
        get
        {
            var groups = SeriesGroups;
            if (groups.Count == 0) return "Nessuna serie in coda.";

            int total = groups.Sum(g => g.Items.Count);
            int completed = groups.Sum(g => g.Items.Count(i => i.Status == DownloadStatus.Completed));
            int active = groups.Sum(g => g.Items.Count(i => i.Status == DownloadStatus.Downloading && !i.IsPostProcessing));
            int converting = groups.Sum(g => g.Items.Count(i => i.IsPostProcessing));
            int pending = groups.Sum(g => g.Items.Count(i =>
                i.Status == DownloadStatus.Pending || i.Status == DownloadStatus.Paused));
            int failed = groups.Sum(g => g.Items.Count(i => i.Status == DownloadStatus.Failed));

            var parts = new List<string> { $"{total} {(total == 1 ? "episodio" : "episodi")}" };
            if (completed > 0) parts.Add($"{completed} {(completed == 1 ? "completato" : "completati")}");
            if (active > 0) parts.Add($"{active} in download");
            if (converting > 0) parts.Add($"{converting} in conversione");
            if (pending > 0) parts.Add($"{pending} in attesa");
            if (failed > 0) parts.Add($"{failed} {(failed == 1 ? "fallito" : "falliti")}");

            return $"{groups.Count} serie · {string.Join(" · ", parts)}";
        }
    }

    /// <summary>
    /// True se l'utente può interagire con i pulsanti di download
    /// (ci sono episodi, non sta caricando episodi né qualità).
    /// </summary>
    public bool CanInteractWithEpisodes =>
        Episodes.Count > 0 && !IsLoadingEpisodes && !IsQualitiesLoading;

    // ============================================================
    //  COSTRUTTORE
    // ============================================================

    public StreamingTabViewModel(
        IStreamingCommunityService service,
        ICb01Service cb01,
        ILoonexService loonex,
        DownloadQueueService queueService,
        FileNameBuilder fileNameBuilder,
        SettingsService settings,
        ILogger<StreamingTabViewModel> logger,
        SharedState shared)
    {
        _service = service;
        _cb01 = cb01;
        _loonex = loonex;
        _queueService = queueService;
        _fileNameBuilder = fileNameBuilder;
        _settings = settings;
        _logger = logger;
        _shared = shared;

        MovieNamingPattern = _settings.Current.StreamingMovieNamingPattern;
        SelectedConversion = DefaultConversion;   // all'avvio: la scelta predefinita
        SeriesNamingPattern = _settings.Current.StreamingSeriesNamingPattern;
        Cb01MovieNamingPattern = _settings.Current.Cb01MovieNamingPattern;
        Cb01SeriesNamingPattern = _settings.Current.Cb01SeriesNamingPattern;
        LoonexMovieNamingPattern = _settings.Current.LoonexMovieNamingPattern;
        LoonexSeriesNamingPattern = _settings.Current.LoonexSeriesNamingPattern;
        SeasonFolderPattern = _settings.Current.SeasonFolderPattern;
        // Slot propri: prima questa riga forzava a 1 il limite di TUTTA la coda,
        // rallentando anche gli anime.
        MaxConcurrency = _settings.Current.MaxConcurrencyStreaming;
        BurnSubtitles = _settings.Current.StreamingBurnSubtitles;
        ConcurrentFragments = Math.Clamp(_settings.Current.StreamingConcurrentFragments, 4, 64);
        _queueService.SetMaxConcurrency(CategoryName, MaxConcurrency);

        SearchResults.CollectionChanged += (_, _) =>
        {
            NotifyPlaceholders();
            OnPropertyChanged(nameof(SearchResultsCountText));
        };

        Episodes.CollectionChanged += (_, e) =>
        {
            OnPropertyChanged(nameof(CanInteractWithEpisodes));
            OnPropertyChanged(nameof(EpisodesCountText));
            OnPropertyChanged(nameof(EpisodesSelectedCountText));
            if (e.Action != NotifyCollectionChangedAction.Add || Episodes.Count == 1) UpdateMoviePreview();
            OnPropertyChanged(nameof(SeasonEpisodesText));
            OnPropertyChanged(nameof(HasSeasonEpisodes));
            OnPropertyChanged(nameof(HasSelectedEpisodes));

            if (e.NewItems != null)
                foreach (StreamingEpisode ep in e.NewItems)
                    ep.PropertyChanged += OnEpisodePropertyChanged;

            if (e.OldItems != null)
                foreach (StreamingEpisode ep in e.OldItems)
                    ep.PropertyChanged -= OnEpisodePropertyChanged;
        };
        AvailableQualities.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CanDownloadMovie));
            OnPropertyChanged(nameof(MovieReadyHint));
        OnPropertyChanged(nameof(SeriesDetailHint));
        };

        // Sync con SharedState SOLO per il badge globale — non per la cartella
        _shared.PropertyChanged += (_, e) =>
        {
            // Non sincronizziamo più BaseDownloadFolder/CreateSeriesFolder:
            // ora sono separate da Anime e vivono in _settings.
        };

        foreach (var item in _queueService.AllItems.Where(i => i.Category == CategoryName))
        {
            _downloads.Add(item);
            AddToGroup(item);
        }

        _queueService.AllItems.CollectionChanged += OnQueueCollectionChanged;

        var statsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        statsTimer.Tick += (_, _) =>
        {
            foreach (var g in SeriesGroups) g.RefreshStats();
            OnPropertyChanged(nameof(GlobalSpeedText));
            OnPropertyChanged(nameof(GlobalSizeText));
            OnPropertyChanged(nameof(GlobalEtaText));
            OnPropertyChanged(nameof(SeriesSummaryText));
            OnPropertyChanged(nameof(HasFailedStreamingItems));
            OnPropertyChanged(nameof(HasActiveStreamingItems));
            OnPropertyChanged(nameof(ShowStreamingRed));
            OnPropertyChanged(nameof(ShowStreamingYellow));
            OnPropertyChanged(nameof(ShowStreamingGreen));
        };
        statsTimer.Start();

        // Notifica ripresa coda streaming
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var restored = _queueService.AllItems.Count(i =>
                    i.Category == CategoryName &&
                    (i.Status == DownloadStatus.Pending || i.Status == DownloadStatus.Paused));

                if (restored > 0)
                {
                    StatusMessage = $"Ripristinati {restored} download in coda dalla sessione precedente. Premi ▶ Avvia tutti per riprenderli.";
                }
            });
        });
    }

    private void OnQueueCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _downloads.Clear();
            SeriesGroups.Clear();
            return;
        }

        if (e.NewItems != null)
            foreach (DownloadItem it in e.NewItems)
                if (it.Category == CategoryName)
                {
                    if (!_downloads.Contains(it)) _downloads.Add(it);
                    AddToGroup(it);
                }

        if (e.OldItems != null)
            foreach (DownloadItem it in e.OldItems)
            {
                _downloads.Remove(it);
                RemoveFromGroup(it);
            }

        OnPropertyChanged(nameof(SeriesSummaryText));
    }

    private void AddToGroup(DownloadItem item)
    {
        if (item.Category != CategoryName) return;

        var seriesName = string.IsNullOrWhiteSpace(item.SeriesName) ? "Senza serie" : item.SeriesName;
        var group = SeriesGroups.FirstOrDefault(g => g.SeriesName == seriesName);

        if (group == null)
        {
            group = new SeriesGroup { SeriesName = seriesName, IsExpanded = false };
            SeriesGroups.Add(group);
        }

        if (!group.Items.Contains(item))
        {
            group.Items.Add(item);
            item.PropertyChanged += OnDownloadItemPropertyChanged;
        }
    }

    private void RemoveFromGroup(DownloadItem item)
    {
        var seriesName = string.IsNullOrWhiteSpace(item.SeriesName) ? "Senza serie" : item.SeriesName;
        var group = SeriesGroups.FirstOrDefault(g => g.SeriesName == seriesName);
        if (group != null)
        {
            item.PropertyChanged -= OnDownloadItemPropertyChanged;
            group.Items.Remove(item);
            if (group.Items.Count == 0) SeriesGroups.Remove(group);
        }
    }

    private void OnDownloadItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not DownloadItem item) return;
        if (e.PropertyName is not (nameof(DownloadItem.Status) or nameof(DownloadItem.IsPostProcessing))) return;

        var seriesName = string.IsNullOrWhiteSpace(item.SeriesName) ? "Senza serie" : item.SeriesName;
        var group = SeriesGroups.FirstOrDefault(g => g.SeriesName == seriesName);
        group?.ScheduleRefresh();
    }

    private void OnEpisodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StreamingEpisode.IsSelected))
        {
            OnPropertyChanged(nameof(EpisodesSelectedCountText));
            OnPropertyChanged(nameof(HasSelectedEpisodes));
        }
    }

    // ============================================================
    //  PROPERTY CHANGED
    // ============================================================

    partial void OnSelectedProviderChanged(string value)
    {
        ClearSearchResults();
        Episodes.Clear();
        Seasons.Clear();
        SelectedResult = null;
        SelectedSeason = null;
        RebuildSeasonGroups();
        AvailableQualities.Clear();
        SelectedQuality = null;
        ClearTracks();
        OnPropertyChanged(nameof(IsCb01));
        OnPropertyChanged(nameof(IsLoonex));
        OnPropertyChanged(nameof(ShowQualityPicker));
        StatusMessage = $"Provider {value} selezionato. Cerca un film o una serie TV per iniziare.";
    }

    partial void OnSelectedResultChanged(MovieSearchResult? value)
    {
        OnPropertyChanged(nameof(SelectedResultName));
        OnPropertyChanged(nameof(HasSelectedResult));
        OnPropertyChanged(nameof(ShowDetailPlaceholder));
        OnPropertyChanged(nameof(IsSelectedResultSeries));
        OnPropertyChanged(nameof(IsSelectedResultMovie));
        ClearDetailContent();
    }

    /// <summary>
    /// Svuota stagioni, episodi, qualità e tracce del titolo aperto. I caricamenti ancora in corso
    /// diventano "superati": prima gli episodi del titolo precedente potevano arrivare dopo e
    /// comparire nel dettaglio di quello nuovo.
    /// </summary>
    private void ClearDetailContent()
    {
        _seasonsSeq++; _episodesSeq++; _qualitiesSeq++;
        IsLoadingEpisodes = false;
        Episodes.Clear();
        Seasons.Clear();
        SelectedSeason = null;
        RebuildSeasonGroups();
        AvailableQualities.Clear();
        SelectedQuality = null;
        ClearTracks();
        IsQualitiesLoading = false;
        OnPropertyChanged(nameof(HasSeasons)); OnPropertyChanged(nameof(HasItaAndSubSeasons));
        SelectedConversion = DefaultConversion;
        NotifyMovieCard();
    }

    partial void OnSelectedSeasonChanged(Season? value)
    {
        UpdateMoviePreview();
        if (value == null) return;
        if (SelectedResult == null || !SelectedResult.IsSeries) return;

        _ = LoadEpisodesForSeasonAsync(SelectedResult.Link, value);
        if (!IsCb01 && !IsLoonex)
            _ = LoadQualitiesForCurrentSelectionAsync();
    }

    partial void OnMovieNamingPatternChanged(string value)
    {
        _settings.Current.StreamingMovieNamingPattern = value;
        _settings.Save();
        OnPropertyChanged(nameof(MoviePatternPreview));
        UpdateMoviePreview();
    }

    partial void OnSeriesNamingPatternChanged(string value)
    {
        _settings.Current.StreamingSeriesNamingPattern = value;
        _settings.Save();
        OnPropertyChanged(nameof(SeriesPatternPreview));
        UpdateMoviePreview();
    }

    partial void OnCb01MovieNamingPatternChanged(string value)
    {
        _settings.Current.Cb01MovieNamingPattern = value;
        _settings.Save();
        OnPropertyChanged(nameof(Cb01MoviePatternPreview));
        UpdateMoviePreview();
    }

    partial void OnCb01SeriesNamingPatternChanged(string value)
    {
        _settings.Current.Cb01SeriesNamingPattern = value;
        _settings.Save();
        OnPropertyChanged(nameof(Cb01SeriesPatternPreview));
        UpdateMoviePreview();
    }

    partial void OnLoonexMovieNamingPatternChanged(string value)
    {
        _settings.Current.LoonexMovieNamingPattern = value;
        _settings.Save();
        OnPropertyChanged(nameof(LoonexMoviePatternPreview));
        UpdateMoviePreview();
    }

    partial void OnLoonexSeriesNamingPatternChanged(string value)
    {
        _settings.Current.LoonexSeriesNamingPattern = value;
        _settings.Save();
        OnPropertyChanged(nameof(LoonexSeriesPatternPreview));
        UpdateMoviePreview();
    }

    partial void OnSeasonFolderPatternChanged(string value)
    {
        _settings.Current.SeasonFolderPattern = value;
        _settings.Save();
        OnPropertyChanged(nameof(SeasonFolderPreview));
        UpdateMoviePreview();
    }

    partial void OnMaxConcurrencyChanged(int value)
    {
        _queueService?.SetMaxConcurrency(CategoryName, value);
        if (_settings != null) { _settings.Current.MaxConcurrencyStreaming = value; _settings.Save(); }
    }

    // ============================================================
    //  RICERCA
    // ============================================================

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (string.IsNullOrWhiteSpace(SearchQuery)) { StatusMessage = "Inserisci un termine."; return; }
        await SearchWithTermAsync(SearchQuery);
    }

    public async Task SearchWithTermAsync(string term)
    {
        if (string.IsNullOrWhiteSpace(term)) { StatusMessage = "Inserisci un termine."; return; }

        SearchQuery = term;
        SaveSearchToHistory(term.Trim());

        int seq = ++_searchSeq;
        // Risultati e Dettaglio della ricerca precedente spariscono subito
        _emptySearchTerm = null;
        ClearSearchResults();
        SelectedResult = null;
        ClearDetailContent();
        IsLoadingSearchResults = true;
        try
        {
            StatusMessage = $"Ricerca in corso per '{term}'...";

            List<MovieSearchResult> results;
            if (IsCb01)
                results = await _cb01.SearchAsync(term);
            else if (IsLoonex)
                results = await _loonex.SearchAsync(term);
            else
                results = await _service.SearchAsync(term);

            if (seq != _searchSeq) return;

            _emptySearchTerm = results.Count == 0 ? term.Trim() : null;
            ResultTypeFilter = "All";   // nuova ricerca: si riparte da "Tutti" (l'ordine scelto resta)
            SetSearchResults(results);
            foreach (var r in results) _ = LoadPosterAsync(r);
            NotifyPlaceholders();

            StatusMessage = $"Trovati {results.Count} risultati per '{term}'.";
        }
        catch (Exception ex)
        {
            if (seq == _searchSeq) StatusMessage = $"Errore: {ex.Message}";
            _logger.LogWarning(ex, "[STREAMING-TAB] Errore ricerca");
        }
        finally { if (seq == _searchSeq) IsLoadingSearchResults = false; }
    }

    [RelayCommand]
    private void ClearSearchHistory()
    {
        SearchHistory.Clear();
        StatusMessage = "Cronologia ricerche svuotata.";
    }

    private void SaveSearchToHistory(string term)
    {
        if (string.IsNullOrEmpty(term)) return;
        var existing = SearchHistory.FirstOrDefault(h =>
            string.Equals(h, term, StringComparison.OrdinalIgnoreCase));
        if (existing != null) SearchHistory.Remove(existing);
        SearchHistory.Insert(0, term);
        while (SearchHistory.Count > 20) SearchHistory.RemoveAt(SearchHistory.Count - 1);
    }

    private static readonly HttpClient _posterHttp = new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Bitmap> _posterCache = new();

    private const string PosterUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";

    private static async Task LoadPosterAsync(MovieSearchResult result)
    {
        if (string.IsNullOrEmpty(result.PosterUrl)) return;

        // Già in cache?
        if (_posterCache.TryGetValue(result.PosterUrl, out var cached))
        {
            await Dispatcher.UIThread.InvokeAsync(() => result.Poster = cached);
            return;
        }

        try
        {
            // Senza User-Agent da browser Cloudflare risponde 403 (pagina di verifica): le locandine CB01 restavano vuote
            using var req = new HttpRequestMessage(HttpMethod.Get, result.PosterUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", PosterUserAgent);
            req.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
            if (Uri.TryCreate(result.PosterUrl, UriKind.Absolute, out var posterUri))
                req.Headers.Referrer = new Uri(posterUri.GetLeftPart(UriPartial.Authority) + "/");
            using var resp = await _posterHttp.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            using var ms = new MemoryStream(bytes);
            var bmp = new Bitmap(ms);

            _posterCache[result.PosterUrl] = bmp;

            await Dispatcher.UIThread.InvokeAsync(() => result.Poster = bmp);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[POSTER] Errore {result.PosterUrl}: {ex.Message}");
        }
    }

    // ============================================================
    //  STAGIONI / EPISODI
    // ============================================================

    partial void OnIsLoadingEpisodesChanged(bool value)
    {
        OnPropertyChanged(nameof(CanInteractWithEpisodes));
        OnPropertyChanged(nameof(ShowDetailPlaceholder));
        OnPropertyChanged(nameof(MovieReadyHint));
        if (!value) UpdateMoviePreview();   // conteggi definitivi a caricamento finito
        OnPropertyChanged(nameof(SeriesDetailHint));
    }

    partial void OnIsQualitiesLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanInteractWithEpisodes));
        OnPropertyChanged(nameof(CanDownloadMovie));
        OnPropertyChanged(nameof(MovieReadyHint));
        OnPropertyChanged(nameof(SeriesDetailHint));
    }

    [RelayCommand]
    private async Task LoadSeasonsAsync(MovieSearchResult? result)
    {
        if (result == null) return;

        // Il dettaglio precedente sparisce subito (anche rianalizzando lo stesso titolo)
        if (ReferenceEquals(SelectedResult, result)) ClearDetailContent();
        else SelectedResult = result;
        int seq = ++_seasonsSeq;
        IsLoadingEpisodes = true;

        try
        {
            StatusMessage = $"Analisi di '{result.Title}'...";
            var seasons = IsCb01
                ? await _cb01.GetSeasonsAsync(result.Link)
                : IsLoonex
                ? await _loonex.GetSeasonsAsync(result.Link)
                : await _service.GetSeasonsAsync(result.Link);
            if (seq != _seasonsSeq || !ReferenceEquals(SelectedResult, result)) return;

            if (seasons.Count == 0)
            {
                result.IsSeries = false;
                OnPropertyChanged(nameof(IsSelectedResultSeries));
                OnPropertyChanged(nameof(IsSelectedResultMovie));
                NotifyMovieCard();

                StatusMessage = IsCb01
                    ? $"Film selezionato: '{result.Title}'. Clicca 'Scarica film' per procedere (Maxstream)."
                    : $"Film selezionato: '{result.Title}'. Clicca 'Scarica film' per procedere.";
                if (!IsCb01 && !IsLoonex) _ = LoadQualitiesForCurrentSelectionAsync();
                return;
            }

            result.IsSeries = true;
            OnPropertyChanged(nameof(IsSelectedResultSeries));
            OnPropertyChanged(nameof(IsSelectedResultMovie));
            NotifyMovieCard();

            Seasons.Clear();
            foreach (var s in seasons) Seasons.Add(s);
            OnPropertyChanged(nameof(HasSeasons)); OnPropertyChanged(nameof(HasItaAndSubSeasons));

            RebuildSeasonGroups();
            StatusMessage = HasSeasonGroups
                ? $"'{result.Title}': {SeasonGroups.Count} serie, {seasons.Count} stagioni caricate."
                : $"'{result.Title}': {seasons.Count} stagioni caricate.";
        }
        catch (Exception ex)
        {
            if (seq == _seasonsSeq) StatusMessage = $"Errore: {ex.Message}";
            _logger.LogWarning(ex, "[STREAMING-TAB] Errore caricamento stagioni");
        }
        finally { if (seq == _seasonsSeq) IsLoadingEpisodes = false; }
    }

    private async Task LoadEpisodesForSeasonAsync(string seriesLink, Season season)
    {
        int seq = ++_episodesSeq;
        int seasonNumber = season.Number;
        IsLoadingEpisodes = true;
        try
        {
            StatusMessage = $"Caricamento episodi stagione {seasonNumber}...";
            var episodes = IsCb01
                ? await _cb01.GetEpisodesAsync(seriesLink, seasonNumber, season.Variant, season.Group)
                : IsLoonex
                ? await _loonex.GetEpisodesAsync(seriesLink, Seasons.IndexOf(season))
                : await _service.GetEpisodesAsync(seriesLink, seasonNumber);
            if (seq != _episodesSeq) return;

            Episodes.Clear();
            foreach (var ep in episodes) Episodes.Add(ep);

            StatusMessage = $"Trovati {episodes.Count} episodi (stagione {seasonNumber}).";
        }
        catch (Exception ex)
        {
            if (seq == _episodesSeq) StatusMessage = $"Errore: {ex.Message}";
            _logger.LogWarning(ex, "[STREAMING-TAB] Errore caricamento episodi");
        }
        finally { if (seq == _episodesSeq) IsLoadingEpisodes = false; }
    }

    private void ClearTracks()
    {
        foreach (var t in AudioTracks.Concat(SubtitleTracks)) t.PropertyChanged -= OnTrackSelectionChanged;
        AudioTracks.Clear();
        SubtitleTracks.Clear();
        NotifyTracksChanged();
    }

    /// <summary>
    /// Mostra le tracce trovate e preseleziona le ultime lingue scelte; se nessuna è
    /// disponibile, l'audio italiano (o quello predefinito della playlist).
    /// </summary>
    private void LoadTracks(MasterTracks tracks)
    {
        ClearTracks();

        var savedAudio = _settings.Current.StreamingAudioLanguages.Split('|', StringSplitOptions.RemoveEmptyEntries);
        var savedSubs = _settings.Current.StreamingSubtitleLanguages.Split('|', StringSplitOptions.RemoveEmptyEntries);

        foreach (var a in tracks.Audios)
        {
            a.IsSelected = savedAudio.Any(a.Matches);
            AudioTracks.Add(a);
        }
        if (AudioTracks.Count > 0 && !AudioTracks.Any(t => t.IsSelected))
            (AudioTracks.FirstOrDefault(t => t.IsItalian) ?? AudioTracks.FirstOrDefault(t => t.IsDefault) ?? AudioTracks[0]).IsSelected = true;

        foreach (var sub in tracks.Subtitles)
        {
            sub.IsSelected = savedSubs.Any(sub.Matches);
            SubtitleTracks.Add(sub);
        }

        foreach (var t in AudioTracks.Concat(SubtitleTracks)) t.PropertyChanged += OnTrackSelectionChanged;
        NotifyTracksChanged();
    }

    private void OnTrackSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MediaTrack.IsSelected)) return;
        _settings.Current.StreamingAudioLanguages = string.Join("|", AudioTracks.Where(t => t.IsSelected).Select(t => t.Key));
        _settings.Current.StreamingSubtitleLanguages = string.Join("|", SubtitleTracks.Where(t => t.IsSelected).Select(t => t.Key));
        _settings.Save();
        NotifyTracksChanged();
    }

    public string AudioCountText => $"{AudioTracks.Count(t => t.IsSelected)} di {AudioTracks.Count}";
    public string SubtitleCountText => $"{SubtitleTracks.Count(t => t.IsSelected)} di {SubtitleTracks.Count}";

    [RelayCommand] private void SelectAllAudio() => SetAll(AudioTracks, true);
    [RelayCommand] private void SelectNoAudio() => SetAll(AudioTracks, false);
    [RelayCommand] private void SelectAllSubtitles() => SetAll(SubtitleTracks, true);
    [RelayCommand] private void SelectNoSubtitles() => SetAll(SubtitleTracks, false);

    private static void SetAll(IEnumerable<MediaTrack> tracks, bool value)
    {
        foreach (var t in tracks) t.IsSelected = value;
    }

    private void NotifyTracksChanged()
    {
        OnPropertyChanged(nameof(AudioCountText));
        OnPropertyChanged(nameof(SubtitleCountText));
        OnPropertyChanged(nameof(HasAudioTracks));
        OnPropertyChanged(nameof(HasSubtitleTracks));
        OnPropertyChanged(nameof(AudioSelectionText));
        OnPropertyChanged(nameof(SubtitleSelectionText));
    }

    partial void OnBurnSubtitlesChanged(bool value)
    {
        _settings.Current.StreamingBurnSubtitles = value;
        _settings.Save();
    }

    partial void OnConcurrentFragmentsChanged(int value)
    {
        _settings.Current.StreamingConcurrentFragments = value;
        _settings.Save();
    }

    private async Task LoadQualitiesForCurrentSelectionAsync()
    {
        int seq = ++_qualitiesSeq;
        IsQualitiesLoading = true;

        try
        {
            AvailableQualities.Clear();
            SelectedQuality = null;
            ClearTracks();

            if (SelectedResult == null) return;
            if (SelectedResult.IsSeries && SelectedSeason == null) return;

            int seasonNum = SelectedSeason?.Number ?? 1;
            bool isSeries = SelectedResult.IsSeries;

            StatusMessage = "Analisi di qualità, audio e sottotitoli...";
            var tracks = await _service.GetAvailableTracksAsync(
                SelectedResult.Link, isSeries, seasonNum, 1);
            if (seq != _qualitiesSeq) return;   // nel frattempo è stato scelto altro
            var qualities = tracks.Videos;
            LoadTracks(tracks);

            AvailableQualities.Add(new VideoQuality
            {
                Name = "Auto (max)",
                Url = "",
                Bandwidth = 0    // ← MODIFICATO
            });

            foreach (var q in qualities) AvailableQualities.Add(q);

            SelectedQuality = AvailableQualities.FirstOrDefault();

            StatusMessage = qualities.Count > 0
                ? $"Qualità: {string.Join(", ", qualities.Select(q => q.Name))} · Audio: {AudioTracks.Count} · Sottotitoli: {SubtitleTracks.Count}"
                : "Nessuna qualità rilevata (uso auto).";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[STREAMING-TAB] Errore caricamento qualità");
            if (seq == _qualitiesSeq) StatusMessage = $"⚠ Errore analisi qualità: {ex.Message}";
        }
        finally
        {
            if (seq == _qualitiesSeq) IsQualitiesLoading = false;
        }
    }

    // ============================================================
    //  DOWNLOAD FILM
    // ============================================================

    [RelayCommand]
    private async Task DownloadMovieAsync(MovieSearchResult? movie)
    {
        movie ??= SelectedResult;
        if (movie == null || movie.IsSeries) return;

        try
        {
            var guard = new EnqueueGuard(_queueService.Repository, CategoryName);
            var keep = await guard.FilterAsync(new List<int> { 1 }, n => n, movie.Title, 0, BaseDownloadFolder, "film");
            if (keep == null) { StatusMessage = "Accodamento annullato: spazio su disco insufficiente."; return; }
            if (keep.Count == 0) { StatusMessage = $"«{movie.Title}» già scaricato in passato: non accodato."; return; }

            if (IsCb01)
            {
                // Il link (HD/SD, Maxstream/Mixdrop) si sceglie al via del download, provando quelli del post
                var links = await _cb01.GetEpisodesAsync(movie.Link, 1);
                if (links.Count == 0) { StatusMessage = "Nessun link Maxstream trovato nel post."; return; }

                var item = BuildDownloadItem(
                    "", movie.Title, 1, movie.Title,
                    contentLink: movie.Link,
                    episodeId: 0,
                    isSeries: false,
                    year: movie.Year ?? "",
                    providerKey: "CB01");

                await _queueService.EnqueueAsync(item);
            }
            else if (IsLoonex)
            {
                // Loonex: film = un solo "episodio" nella prima stagione. videoId nel Link.
                var episodes = await _loonex.GetEpisodesAsync(movie.Link, 0);
                var videoId = episodes.Count > 0 ? episodes[0].Link : null;
                if (string.IsNullOrEmpty(videoId)) { StatusMessage = "Nessun video trovato."; return; }

                var vid = videoId;
                Func<CancellationToken, Task<string?>> extractor = ct => _loonex.GetVideoUrlAsync(vid, ct);

                var item = BuildDownloadItem(
                    "", movie.Title, 1, movie.Title,
                    urlExtractor: extractor,
                    contentLink: vid,
                    episodeId: 0,
                    isSeries: false,
                    year: movie.Year ?? "",
                    providerKey: "Loonex");

                await _queueService.EnqueueAsync(item);
            }
            else
            {
                var link = movie.Link;
                Func<CancellationToken, Task<string?>> extractor = _ => _service.GetMovieStreamUrlAsync(link);

                var item = BuildDownloadItem(
                    "", movie.Title, 1, movie.Title,
                    urlExtractor: extractor,
                    contentLink: movie.Link,
                    episodeId: 0,
                    isSeries: false,
                    year: movie.Year ?? "");

                await _queueService.EnqueueAsync(item);
            }

            StatusMessage = $"Film accodato: {movie.Title}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Errore: {ex.Message}";
            _logger.LogWarning(ex, "[STREAMING-TAB] Errore download film");
        }
    }

    // ============================================================
    //  DOWNLOAD EPISODI SELEZIONATI
    // ============================================================

    [RelayCommand]
    private async Task DownloadSelectedEpisodesAsync()
    {
        var selected = Episodes.Where(e => e.IsSelected).ToList();
        if (selected.Count == 0) { StatusMessage = "Nessun episodio selezionato."; return; }
        if (IsBatchActive) { StatusMessage = "Accodamento già in corso."; return; }
        if (SelectedResult == null || SelectedSeason == null) return;

        _guard = null;
        _batchCts = new CancellationTokenSource();
        var token = _batchCts.Token;
        IsBatchActive = true;

        try
        {
            var seriesName = QueueGroupName(SelectedResult, SelectedSeason);

            var seasonNumber = SelectedSeason.Number;

            var toDownload = new List<StreamingEpisode>();
            int skipped = 0;
            foreach (var ep in selected)
            {
                var epNum = int.TryParse(ep.Number, out var n) ? n : 0;
                if (_queueService.ContainsEpisode(CategoryName, seriesName, epNum)) { skipped++; continue; }
                toDownload.Add(ep);
            }

            if (toDownload.Count == 0)
            {
                StatusMessage = $"Tutti i {skipped} episodi selezionati già in coda.";
                return;
            }

            var queued = await EnqueueEpisodesAsync(
                SelectedResult.Link, seasonNumber, seriesName, toDownload, token, SelectedSeason.Group);

            var msg = $"{queued} episodi accodati";
            if (skipped > 0) msg += $", {skipped} già in coda";
            StatusMessage = msg + (_guard?.Note ?? "") + ".";
        }
        catch (OperationCanceledException) { StatusMessage = "Annullato."; }
        catch (Exception ex) { StatusMessage = $"Errore: {ex.Message}"; }
        finally
        {
            _batchCts?.Dispose();
            _batchCts = null;
            IsBatchActive = false;
        }
    }

    // ============================================================
    //  SCARICA STAGIONE / SERIE
    // ============================================================

    [RelayCommand]
    private async Task DownloadCurrentSeasonAsync()
    {
        if (SelectedResult == null || SelectedSeason == null) return;
        if (IsBatchActive) { StatusMessage = "Accodamento già in corso."; return; }

        var season = SelectedSeason;
        var series = SelectedResult;

        if (Episodes.Count == 0)
            await LoadEpisodesForSeasonAsync(series.Link, season);

        if (Episodes.Count == 0)
        {
            StatusMessage = $"Nessun episodio per la stagione {season.Number}.";
            return;
        }

        _guard = null;
        _batchCts = new CancellationTokenSource();
        var token = _batchCts.Token;
        IsBatchActive = true;

        try
        {
            var seriesName = QueueGroupName(series, season);

            var toAdd = new List<StreamingEpisode>();
            foreach (var ep in Episodes)
            {
                var epNum = int.TryParse(ep.Number, out var n) ? n : 0;
                if (epNum <= 0) continue;
                if (_queueService.ContainsEpisode(CategoryName, seriesName, epNum)) continue;
                toAdd.Add(ep);
            }

            var queued = await EnqueueEpisodesAsync(
                series.Link, season.Number, seriesName, toAdd, token, season.Group);

            StatusMessage = queued > 0
                ? $"Stagione {season.Number}: {queued} episodi accodati."
                : "Nessun nuovo episodio da accodare.";
        }
        catch (OperationCanceledException) { StatusMessage = "Annullato."; }
        catch (Exception ex)
        {
            StatusMessage = $"Errore: {ex.Message}";
            _logger.LogWarning(ex, "[STREAMING-TAB] Errore scarica stagione");
        }
        finally
        {
            _batchCts?.Dispose();
            _batchCts = null;
            IsBatchActive = false;
        }
    }

    [RelayCommand]
    private async Task DownloadAllSeasonsAsync(string? only)
    {
        if (SelectedResult == null) return;
        if (Seasons.Count == 0) { StatusMessage = "Nessuna stagione."; return; }
        // "ita" = tutte le stagioni in italiano, "sub" = solo quelle sottotitolate, null = tutte
        // Più serie nella pagina (Loonex): solo quella scelta nel menu "Serie"
        var pool = HasSeasonGroups ? VisibleSeasons.ToList() : Seasons.ToList();
        var chosen = pool.Where(s => only switch { "sub" => s.IsSubVariant, "ita" => !s.IsSubVariant, _ => true }).ToList();
        if (chosen.Count == 0) { StatusMessage = "Nessuna stagione in questa lingua."; return; }
        if (IsBatchActive) { StatusMessage = "Accodamento già in corso."; return; }

        var series = SelectedResult;
        _guard = null;
        _batchCts = new CancellationTokenSource();
        var token = _batchCts.Token;
        IsBatchActive = true;

        int totalQueued = 0;
        int seasonIdx = 0;
        var failedSeasons = new List<string>();

        try
        {
            foreach (var season in chosen)
            {
                token.ThrowIfCancellationRequested();
                seasonIdx++;

                var seriesName = QueueGroupName(series, season);

                StatusMessage = $"{season.DisplayName} ({seasonIdx}/{chosen.Count})...";

                try
                {
                    // Il sito a volte non risponde (proxy lento, browser che si riavvia): si riprova
                    // prima di saltare la stagione, e se manca la si segnala
                    List<StreamingEpisode> eps = new();
                    for (int attempt = 1; attempt <= 3; attempt++)
                    {
                        try
                        {
                            eps = IsCb01
                                ? await _cb01.GetEpisodesAsync(series.Link, season.Number, season.Variant, season.Group)
                                : IsLoonex
                                ? await _loonex.GetEpisodesAsync(series.Link, Seasons.IndexOf(season))
                                : await _service.GetEpisodesAsync(series.Link, season.Number);
                            if (eps.Count > 0) break;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) when (attempt < 3)
                        {
                            _logger.LogWarning(ex, "[STREAMING-TAB] Episodi stagione {N}: tentativo {A}/3 fallito", season.Number, attempt);
                        }
                        if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(3 * attempt), token);
                    }
                    if (eps.Count == 0) throw new InvalidOperationException("nessun episodio letto dal sito");

                    var toAdd = IsLoonex
                        ? eps.Where(ep => ep.IsMovie || (int.TryParse(ep.Number, out var n) && n > 0)).ToList()
                        : IsCb01
                        ? eps.Where(ep => int.TryParse(ep.Number, out var n) && n > 0).ToList()
                        : eps.Where(ep => ep.EpisodeId > 0).ToList();

                    var queued = await EnqueueEpisodesAsync(
                        series.Link, season.Number, seriesName, toAdd, token, season.Group);

                    totalQueued += queued;
                    StatusMessage = $"Accodati: {totalQueued} episodi ({seasonIdx}/{chosen.Count} stagioni)";
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    failedSeasons.Add(season.DisplayName);
                    _logger.LogWarning(ex, "[STREAMING-TAB] Errore stagione {N}", season.Number);
                }
            }

            StatusMessage = $"Tutta la serie: {totalQueued} episodi accodati{_guard?.Note}." +
                (failedSeasons.Count > 0
                    ? $" ⚠ Non accodate (riprova con «Scarica stagione»): {string.Join(", ", failedSeasons)}."
                    : "");
        }
        catch (OperationCanceledException) { StatusMessage = $"Annullato dopo {totalQueued}."; }
        catch (Exception ex)
        {
            StatusMessage = $"Errore: {ex.Message}";
        }
        finally
        {
            _batchCts?.Dispose();
            _batchCts = null;
            IsBatchActive = false;
        }
    }

    // ============================================================
    //  ACCODAMENTO EPISODI
    // ============================================================

    /// <summary>
    /// Accoda subito gli episodi senza estrarre prima gli URL: l'estrazione avviene
    /// all'avvio di ciascun download. I token vixcloud scadono in poco tempo, quindi
    /// pre-estrarli per un'intera stagione era solo attesa sprecata (venivano
    /// comunque ri-estratti per tutti gli episodi non partiti subito).
    /// </summary>
    /// <summary>Controlli dell'accodamento in corso (una scelta vale per tutte le stagioni).</summary>
    private EnqueueGuard? _guard;

    private async Task<int> EnqueueEpisodesAsync(
        string seriesLink, int seasonNumber, string seriesName,
        List<StreamingEpisode> episodes, CancellationToken ct, string group = "")
    {
        if (episodes.Count == 0) return 0;

        _guard ??= new EnqueueGuard(_queueService.Repository, CategoryName);
        var filtered = await _guard.FilterAsync(episodes,
            e => (IsCb01 || IsLoonex) && e.IsMovie ? 0 : (int.TryParse(e.Number, out var k) ? k : 0),
            seriesName, seasonNumber, BaseDownloadFolder);
        if (filtered == null) throw new OperationCanceledException();
        episodes = filtered;
        if (episodes.Count == 0) return 0;

        var existing = _queueService.SnapshotExistingEpisodeKeys(CategoryName, seriesName);
        var items = new List<DownloadItem>(episodes.Count);

        foreach (var ep in episodes.OrderBy(e => int.TryParse(e.Number, out var n) ? n : 0))
        {
            ct.ThrowIfCancellationRequested();

            var epNum = int.TryParse(ep.Number, out var parsed) ? parsed : 0;

            // CB01: film collegato nella pagina della serie → si accoda come un film
            if (IsCb01 && ep.IsMovie)
            {
                var yearMatch = System.Text.RegularExpressions.Regex.Match(ep.Link, @"-(\d{4})/?$");
                items.Add(BuildDownloadItem(
                    "", ep.Title, 1, ep.Title,
                    contentLink: ep.Link, episodeId: 0, isSeries: false,
                    year: yearMatch.Success ? yearMatch.Groups[1].Value : "",
                    providerKey: "CB01", subIta: ep.IsSubIta));
                continue;
            }

            // Loonex: speciali senza numero intero (es. "Episodio 1x05.5") → video a sé col titolo della puntata
            if (IsLoonex && ep.IsMovie)
            {
                var specialLink = ep.Link;
                // "Episodio 1x05.5" ha senso solo col nome della serie; un film ("Ben 10 - Alien X Tinction") ha già il suo
                var rootTitle = SelectedResult?.Title ?? seriesName;
                var specialName = ep.Title.StartsWith("Episodio", StringComparison.OrdinalIgnoreCase)
                    ? $"{seriesName} - {ep.Title}"
                    : ep.Title.Contains(rootTitle, StringComparison.OrdinalIgnoreCase) ? ep.Title : $"{rootTitle} - {ep.Title}";
                items.Add(BuildDownloadItem(
                    "", specialName, 1, ep.Title,
                    urlExtractor: ct => _loonex.GetVideoUrlAsync(specialLink, ct),
                    contentLink: specialLink, episodeId: 0, isSeries: false,
                    providerKey: "Loonex"));
                continue;
            }

            if (epNum <= 0 || !existing.Add(epNum)) continue;

            Func<CancellationToken, Task<string?>>? extractor = null;
            string provKey;

            if (IsCb01)
            {
                provKey = "CB01";
            }
            else if (IsLoonex)
            {
                var videoId = ep.Link;
                extractor = ct => _loonex.GetVideoUrlAsync(videoId, ct);
                provKey = "Loonex";
            }
            else
            {
                int? epId = ep.EpisodeId > 0 ? ep.EpisodeId : null;
                extractor = _ => _service.GetVideoUrlAsync(
                    seriesLink, isSeries: true,
                    seasonNumber: seasonNumber, episodeNumber: epNum,
                    episodeId: epId);
                provKey = "StreamingCommunity";
            }

            items.Add(BuildDownloadItem(
                "", seriesName, epNum, ep.Title, seasonNumber,
                extractor, null,
                contentLink: IsLoonex ? ep.Link : seriesLink,
                episodeId: ep.EpisodeId,
                isSeries: true,
                providerKey: provKey,
                subIta: IsCb01 && ep.IsSubIta,
                cb01Group: IsCb01 ? group : ""));
        }

        await _queueService.EnqueueManyAsync(items);
        _logger.LogInformation(
            "[STREAMING-TAB] Accodati {Count} episodi di '{Series}' (URL estratti all'avvio di ogni download)",
            items.Count, seriesName);
        return items.Count;
    }

    [RelayCommand]
    private void CancelBatch()
    {
        _batchCts?.Cancel();
        StatusMessage = "Annullamento...";
    }

    // ============================================================
    //  HELPER
    // ============================================================

    /// <summary>
    /// Nome del gruppo in coda: "Titolo S01" con più stagioni, "+ Sub ITA" per la versione sottotitolata
    /// (così ITA e Sub ITA della stessa stagione restano separati e non si scartano a vicenda).
    /// </summary>
    private string QueueGroupName(MovieSearchResult series, Season season)
    {
        // Pagine con più serie (es. Beyblade): ogni serie col suo nome, "Beyblade V-Force S01"
        var title = season.GroupTitle.Length > 0 ? season.GroupTitle : series.Title;
        // Loonex: conta le stagioni della sola serie (una serie con una stagione resta senza "S01")
        var count = IsLoonex ? Seasons.Count(s => s.GroupTitle == season.GroupTitle) : Seasons.Count;
        var name = count > 1 ? $"{title} S{season.Number:D2}" : title;
        return season.IsSubVariant ? $"{name} Sub ITA" : name;
    }

    private DownloadItem BuildDownloadItem(
        string videoUrl, string seriesName,
        int episodeNumber, string title,
        int seasonNumber = 0,
        Func<CancellationToken, Task<string?>>? urlExtractor = null,
        Func<CancellationToken, Task<string?>>? audioExtractor = null,
        string contentLink = "",
        int episodeId = 0,
        bool isSeries = false,
        string year = "",
        string providerKey = "StreamingCommunity",
        bool subIta = false,
        string cb01Group = "")
    {
        var isCb01Provider = providerKey == "CB01";
        var isLoonexProvider = providerKey == "Loonex";
        var pattern = PatternFor(providerKey, isSeries);

        var item = new DownloadItem
        {
            Url = videoUrl,
            SeriesName = seriesName,
            EpisodeNumber = episodeNumber,
            SeasonNumber = seasonNumber,
            EpisodeTitle = title,
            Year = year,
            Status = DownloadStatus.Pending,
            Category = CategoryName,
            UrlExtractor = urlExtractor,
            AudioExtractor = audioExtractor,
            CookieExtractor = isCb01Provider ? null
                : isLoonexProvider ? (async token => await _loonex.GetSessionCookiesNetscapeAsync(token))
                : (async token => await _service.GetSessionCookiesNetscapeAsync()),
            QualityName = (isCb01Provider || isLoonexProvider) ? "" : (SelectedQuality?.Name ?? ""),
            ProviderKey = providerKey,
            Conversion = isCb01Provider ? (SelectedConversion?.Mode ?? VideoConversion.Original) : VideoConversion.Original,
            AudioLanguages = isCb01Provider
                ? Cb01Service.EncodeTag(subIta, cb01Group)
                : isLoonexProvider ? ""
                : string.Join("|", AudioTracks.Where(t => t.IsSelected).Select(t => t.Key)),
            SubtitleLanguages = (isCb01Provider || isLoonexProvider) ? "" : string.Join("|", SubtitleTracks.Where(t => t.IsSelected).Select(t => t.Key)),
            BurnSubtitles = (isCb01Provider || isLoonexProvider) ? false : (BurnSubtitles && SubtitleTracks.Any(t => t.IsSelected)),

            ContentLink = contentLink,
            EpisodeId = episodeId,
            IsSeries = isSeries
        };

        // CB01: link e nome file reale si conoscono solo al via (il percorso viene ricalcolato allora)
        if (isCb01Provider) _cb01.AttachExtractor(item);

        var dummy = string.IsNullOrEmpty(videoUrl)
            ? "https://placeholder/episode.mp4"
            : videoUrl;
        item.DestinationPath = _fileNameBuilder.BuildDestinationPath(
            item, dummy, title, patternOverride: pattern);
        return item;
    }

    // ============================================================
    //  SELEZIONE EPISODI
    // ============================================================

    [RelayCommand]
    private void SelectAllEpisodes()
    {
        foreach (var ep in Episodes) ep.IsSelected = true;
        StatusMessage = $"Selezionati {Episodes.Count} episodi.";
    }

    [RelayCommand]
    private void DeselectAllEpisodes()
    {
        foreach (var ep in Episodes) ep.IsSelected = false;
        StatusMessage = "Deselezionati.";
    }

    [RelayCommand]
    private void InvertEpisodeSelection()
    {
        foreach (var ep in Episodes) ep.IsSelected = !ep.IsSelected;
        StatusMessage = "Selezione invertita.";
    }

    // ============================================================
    //  CONTROLLI GLOBALI CODA
    // ============================================================

    [RelayCommand]
    private void StartAll()
    {
        var count = _queueService.AllItems.Count(i =>
            i.Category == CategoryName &&
            (i.Status == DownloadStatus.Pending ||
             i.Status == DownloadStatus.Paused ||
             i.Status == DownloadStatus.Failed));

        if (count == 0) { StatusMessage = "Nessun download da avviare."; return; }
        _queueService.StartAll(CategoryName);
        StatusMessage = $"Avvio di {count} download.";
    }

    [RelayCommand]
    private void PauseAll()
    {
        _queueService.PauseAll(CategoryName);
        StatusMessage = "Download di film e serie in pausa.";
    }

    [RelayCommand]
    private void CancelAllDownloads()
    {
        _queueService.CancelAll(CategoryName);
        StatusMessage = "Annullati.";
    }

    [RelayCommand]
    private async Task DeleteEverythingAsync()
    {
        await _queueService.DeleteEverythingAsync(CategoryName);
        StatusMessage = "Eliminati.";
    }

    [RelayCommand]
    private void ClearCompleted()
    {
        _queueService.ClearCompleted(CategoryName);
        StatusMessage = "Rimossi completati.";
    }

    [RelayCommand]
    private void ClearCancelledDownloads()
    {
        _queueService.ClearCancelled(CategoryName);
        StatusMessage = "Rimossi annullati.";
    }

    [RelayCommand]
    private void ClearFailedDownloads()
    {
        _queueService.ClearFailed(CategoryName);
        StatusMessage = "Rimossi failed.";
    }

    // ============================================================
    //  METODI PUBBLICI (per code-behind)
    // ============================================================

    public void ResumeItemPublic(DownloadItem item) => _queueService.ResumeItem(item);
    public void ForceItemPublic(DownloadItem item) => _queueService.ForceQueueItem(item);
    public void UnforceItemPublic(DownloadItem item) => _queueService.UnforceQueueItem(item);
    public void CancelItemPublic(DownloadItem item) => _queueService.CancelItem(item);
    /// <summary>Toglie l'episodio dalla lista. Se il download è in corso non lo toglie (false): va annullato prima.</summary>
    public async Task<bool> RemoveItemPublicAsync(DownloadItem item)
    {
        if (item.Status == DownloadStatus.Downloading) return false;
        await _queueService.RemoveItemAsync(item);
        return true;
    }
    public Task RetryItemPublicAsync(DownloadItem item) => _queueService.RetryItemAsync(item);

    public void ResumeGroupPublic(SeriesGroup g)
    {
        foreach (var i in g.Items.ToList()) _queueService.ResumeItem(i);
    }

    public void ForceGroupPublic(SeriesGroup g) => _queueService.ForceQueueGroup(g);
    public void UnforceGroupPublic(SeriesGroup g) => _queueService.UnforceQueueGroup(g);
    public void CancelGroupPublic(SeriesGroup g) => _queueService.CancelGroup(g);

    /// <summary>Toglie la serie dalla lista. Se un episodio è in download non toglie nulla (false).</summary>
    public async Task<bool> RemoveGroupPublicAsync(SeriesGroup g)
    {
        // Tutta la serie in un colpo (una query e un solo aggiornamento della lista), come nella tab
        // Anime: uno alla volta ogni episodio aspettava database e interfaccia, e sotto carico si sentiva
        var items = g.Items.ToList();
        if (items.Count == 0) return true;
        if (items.Any(i => i.Status == DownloadStatus.Downloading)) return false;
        // Il gruppo sparisce subito dalla lista: altrimenti si svuotava un episodio alla volta,
        // ridisegnando la serie a ogni rimozione
        foreach (var i in items) i.PropertyChanged -= OnDownloadItemPropertyChanged;
        SeriesGroups.Remove(g);
        await _queueService.RemoveManyAsync(items);
        return true;
    }

    public Task RetryFailedGroupPublicAsync(SeriesGroup g)
        => _queueService.RetryFailedInGroupAsync(g);

    public Task RetryCancelledGroupPublicAsync(SeriesGroup g)
        => _queueService.RetryCancelledInGroupAsync(g);

    // ============================================================
    //  IMPOSTAZIONI
    // ============================================================

    [RelayCommand]
    private void SaveSettings()
    {
        _settings.Current.StreamingMovieNamingPattern = MovieNamingPattern;
        _settings.Current.StreamingSeriesNamingPattern = SeriesNamingPattern;
        _settings.Current.StreamingCreateSeriesFolder = CreateSeriesFolder;
        _settings.Current.StreamingBaseDownloadFolder = BaseDownloadFolder;
        _settings.Current.SeasonFolderPattern = SeasonFolderPattern;
        _settings.Current.MaxConcurrencyStreaming = MaxConcurrency;
        _settings.Save();
        StatusMessage = "Impostazioni salvate.";
    }

    public void SetBaseDownloadFolder(string folder)
    {
        _settings.Current.StreamingBaseDownloadFolder = folder;
        _settings.Save();
        OnPropertyChanged(nameof(BaseDownloadFolder));
        UpdateMoviePreview();
    }

    // ============================================================
    //  FILTRI E ORDINE DEI RISULTATI DELLA RICERCA
    // ============================================================

    /// <summary>Tutti i risultati dell'ultima ricerca; <see cref="SearchResults"/> mostra quelli filtrati e ordinati.</summary>
    private readonly List<MovieSearchResult> _allSearchResults = new();

    /// <summary>Filtro per tipo: All, Film, Serie (si vede solo se ci sono entrambi).</summary>
    [ObservableProperty] private string _resultTypeFilter = "All";
    public bool HasMixedResultTypes => _allSearchResults.Any(r => r.IsSeries) && _allSearchResults.Any(r => !r.IsSeries);
    public int CountAllResults => _allSearchResults.Count;
    public int CountFilmResults => _allSearchResults.Count(r => !r.IsSeries);
    public int CountSeriesResults => _allSearchResults.Count(r => r.IsSeries);
    public bool IsResultTypeAll => ResultTypeFilter == "All";
    public bool IsResultTypeFilm => ResultTypeFilter == "Film";
    public bool IsResultTypeSeries => ResultTypeFilter == "Serie";
    [RelayCommand] private void SetResultTypeFilter(string value) => ResultTypeFilter = value;
    partial void OnResultTypeFilterChanged(string value) => RebuildSearchResults();

    /// <summary>Ordine: Rel (come li dà il sito), YearDesc, YearAsc. Si vede solo se i risultati hanno un anno.</summary>
    [ObservableProperty] private string _resultSort = "Rel";
    public bool HasResultYears => _allSearchResults.Count(r => YearOf(r) != null) > 1;
    public bool IsResultSortRel => ResultSort == "Rel";
    public bool IsResultSortYearDesc => ResultSort == "YearDesc";
    public bool IsResultSortYearAsc => ResultSort == "YearAsc";
    public bool HasResultFilters => _allSearchResults.Count > 1;
    [RelayCommand] private void SetResultSort(string value) => ResultSort = value;
    partial void OnResultSortChanged(string value) => RebuildSearchResults();

    private static int? YearOf(MovieSearchResult r) => int.TryParse(r.Year, out var y) ? y : null;

    private void SetSearchResults(IEnumerable<MovieSearchResult> results)
    {
        _allSearchResults.Clear();
        _allSearchResults.AddRange(results);
        RebuildSearchResults();
    }

    private void ClearSearchResults()
    {
        _allSearchResults.Clear();
        RebuildSearchResults();
    }

    private void RebuildSearchResults()
    {
        var shown = _allSearchResults.AsEnumerable()
            .Where(r => ResultTypeFilter switch { "Film" => !r.IsSeries, "Serie" => r.IsSeries, _ => true });
        // Senza anno in fondo; a parità d'anno resta l'ordine del sito
        shown = ResultSort switch
        {
            "YearDesc" => shown.OrderBy(r => YearOf(r) == null).ThenByDescending(r => YearOf(r) ?? 0),
            "YearAsc" => shown.OrderBy(r => YearOf(r) == null).ThenBy(r => YearOf(r) ?? 0),
            _ => shown
        };
        var list = shown.ToList();
        if (!list.SequenceEqual(SearchResults))
        {
            SearchResults.Clear();
            foreach (var r in list) SearchResults.Add(r);
        }
        foreach (var n in new[] { nameof(HasResultYears), nameof(IsResultSortRel), nameof(IsResultSortYearDesc), nameof(IsResultSortYearAsc),
                                  nameof(HasResultFilters), nameof(SearchResultsCountText), nameof(HasMixedResultTypes), nameof(CountAllResults), nameof(CountFilmResults), nameof(CountSeriesResults),
                                  nameof(IsResultTypeAll), nameof(IsResultTypeFilm), nameof(IsResultTypeSeries) })
            OnPropertyChanged(n);
    }

}