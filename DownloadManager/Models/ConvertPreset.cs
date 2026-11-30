namespace DownloadManager.Models;

/// <summary>
/// Profili della tab "Converti". Il valore è salvato nelle impostazioni: i numeri non vanno cambiati.
/// </summary>
public enum ConvertPreset
{
    /// <summary>Player web, solo il necessario: copia ciò che va già bene, ricodifica il resto. Salta i file già compatibili.</summary>
    WebAuto = 0,
    /// <summary>Player web, ricodifica completa: H.264 + AAC sempre.</summary>
    WebH264 = 1,
    /// <summary>Player web leggero: H.264 al massimo 1280×720 + AAC 128 kbps.</summary>
    Web720 = 2,
    /// <summary>Sistema solo l'audio per il web (AAC); il video resta copiato.</summary>
    WebAudio = 3,
    /// <summary>Cambio di contenitore in MP4, nessuna ricodifica.</summary>
    Mp4Remux = 4,
    /// <summary>File più leggero: video HEVC (H.265). Non adatto a tutti i browser.</summary>
    HevcSmall = 5,
    /// <summary>Estrae una o tutte le tracce audio (formato a scelta).</summary>
    ExtractAudio = 6,
    /// <summary>Estrae i sottotitoli testuali in file .srt.</summary>
    SubtitlesSrt = 7,
    /// <summary>Cambio di contenitore in MKV, nessuna ricodifica (tiene tutto, anche i sottotitoli immagine).</summary>
    MkvRemux = 8,
    /// <summary>TV, telefoni e console: H.264 fino a 1080p, livello 4.1, AAC stereo.</summary>
    Compat1080 = 9,
    /// <summary>Da mandare nelle chat: 480p molto leggero.</summary>
    Mobile480 = 10,
    /// <summary>WebM: VP9 + Opus.</summary>
    WebM = 11,
    /// <summary>AV1: il più leggero, per dispositivi recenti.</summary>
    Av1 = 12,
    /// <summary>Vecchi lettori DVD / USB: AVI Xvid + MP3.</summary>
    AviXvid = 13,
    /// <summary>Aggiunge al video sottotitoli esterni (.srt, .ass, .vtt) come tracce attivabili.</summary>
    EmbedSubtitles = 14,
    /// <summary>Imprime un sottotitolo nell'immagine (sempre visibile, ricodifica il video).</summary>
    BurnSubtitles = 15,
}

/// <summary>Chi codifica il video quando va ricodificato.</summary>
public enum ConvertEncoder
{
    Cpu = 0,
    /// <summary>Scheda video (NVIDIA, Intel, AMD); se non disponibile si ripiega sul processore.</summary>
    Gpu = 1,
}

/// <summary>Formato dell'audio estratto.</summary>
public enum AudioExtractFormat
{
    Mp3 = 0,
    /// <summary>AAC in .m4a.</summary>
    M4a = 1,
    Flac = 2,
    Wav = 3,
    /// <summary>Traccia copiata così com'è, in .mka (nessuna perdita, nessuna ricodifica).</summary>
    Original = 4,
}

/// <summary>Un sottotitolo esterno: file .srt/.ass/.vtt accanto al video, o scelto dall'utente.</summary>
/// <param name="Path">Percorso del PC, oppure del server se <paramref name="OnServer"/>.</param>
/// <param name="Language">Codice lingua a 3 lettere ("ita", "eng"), "" se non indicato nel nome.</param>
public sealed record ExternalSubtitle(string Path, bool OnServer, string Language, bool Forced)
{
    public string FileName => Path[(Path.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];
}

/// <summary>Scelta della traccia per i profili che la chiedono (audio da estrarre, sottotitolo da imprimere o aggiungere).</summary>
public sealed record TrackChoice(string Label, int? InternalIndex = null, ExternalSubtitle? External = null, bool All = false, bool IsImage = false)
{
    public override string ToString() => Label;
}

/// <summary>Scelte dell'utente per una conversione.</summary>
/// <param name="HevcToH264">Web automatico: anche l'HEVC diventa H.264 (Firefox e molti browser non lo riproducono).</param>
/// <param name="ReplaceOriginal">Il file convertito prende il posto dell'originale (solo dopo la verifica).</param>
/// <param name="AudioFormat">Estrai audio: formato.</param>
/// <param name="Track">Traccia scelta (audio da estrarre, sottotitolo); null = automatica (italiano se c'è).</param>
/// <param name="OutputStem">Nome del file convertito senza estensione; null = automatico.</param>
/// <param name="NameSuffix">Suffisso del nome proposto con "Tieni l'originale" (es. ".web"); null = quello del profilo.</param>
public sealed record ConvertOptions(
    ConvertPreset Preset,
    ConvertEncoder Encoder = ConvertEncoder.Cpu,
    bool HevcToH264 = true,
    bool ReplaceOriginal = false,
    AudioExtractFormat AudioFormat = AudioExtractFormat.Mp3,
    TrackChoice? Track = null,
    string? OutputStem = null,
    string? NameSuffix = null)
{
    /// <summary>I profili che creano un file in più (estrazioni, 480p…) non sostituiscono mai l'originale.</summary>
    public bool EffectiveReplace => ReplaceOriginal && ConvertPresetOption.For(Preset).CanReplace;
}

/// <summary>Voce del menu "Profilo" con la spiegazione di cosa comporta.</summary>
/// <param name="Group">Gruppo nel menu.</param>
/// <param name="DefaultSuffix">Aggiunto al nome proposto quando l'originale resta (es. "Film.web").</param>
/// <param name="ProducesVideo">Il risultato è un video (per i nomi: con "Tieni l'originale" il nome deve cambiare).</param>
/// <param name="NeedsTrackChoice">Ogni file chiede quale traccia usare (letta dopo l'aggiunta).</param>
public sealed record ConvertPresetOption(ConvertPreset Preset, string Group, string Title, string Details,
    string DefaultSuffix, bool CanReplace = true, bool UsesEncoder = false, bool ShowsHevcChoice = false,
    bool ProducesVideo = true, bool NeedsTrackChoice = false, bool ShowsAudioFormat = false)
{
    public const string GroupWeb = "Player web";
    public const string GroupDevices = "Dispositivi e formati";
    public const string GroupSize = "Spazio e contenitore";
    public const string GroupExtract = "Audio e sottotitoli";

    public static IReadOnlyList<ConvertPresetOption> All { get; } = new[]
    {
        // ---------------- Player web
        new ConvertPresetOption(ConvertPreset.WebAuto, GroupWeb, "Player web · automatico (consigliato)",
            "Fa solo quello che serve perché il video si veda in tutti i browser (Plyr, Video.js, HTML5): il video H.264 viene copiato " +
            "senza perdita, quello non compatibile (HEVC, H.264 10-bit, Xvid, MPEG-2, VC-1…) diventa H.264; l'audio AC3, E-AC3, DTS, " +
            "TrueHD, FLAC diventa AAC stereo con i dialoghi in primo piano; l'italiano va come prima traccia. Contenitore MP4 con l'indice " +
            "in testa (parte subito in streaming). I file già compatibili vengono saltati senza toccarli (sul server senza nemmeno scaricarli).",
            ".web", UsesEncoder: true, ShowsHevcChoice: true),
        new ConvertPresetOption(ConvertPreset.WebH264, GroupWeb, "Player web · ricodifica completa H.264 + AAC",
            "Ricodifica sempre video (H.264 profilo High, CRF 21) e ogni traccia audio (AAC stereo 192 kbps, volume normalizzato), " +
            "anche se il file era già compatibile. Massima compatibilità, qualità visiva praticamente identica; più lento.",
            ".web", UsesEncoder: true),
        new ConvertPresetOption(ConvertPreset.Web720, GroupWeb, "Player web · leggero 720p (telefoni, connessioni lente)",
            "Come la ricodifica completa ma il video viene ridotto al massimo a 1280×720 (i video più piccoli restano come sono) e " +
            "l'audio è AAC stereo a 128 kbps: file molto più leggeri, adatti allo streaming su rete mobile. È un file in più: l'originale resta.",
            ".720p", CanReplace: false, UsesEncoder: true),
        new ConvertPresetOption(ConvertPreset.WebAudio, GroupWeb, "Player web · sistema solo l'audio (AAC)",
            "Il video viene copiato così com'è (veloce, nessuna perdita); le tracce audio che i browser non riproducono (AC3, E-AC3, DTS, " +
            "TrueHD, FLAC…) diventano AAC stereo, quelle già compatibili restano. Risolve il video muto nel browser; un video HEVC resta HEVC.",
            ".web"),

        // ---------------- Dispositivi e formati
        new ConvertPresetOption(ConvertPreset.Compat1080, GroupDevices, "TV, telefoni e console · H.264 fino a 1080p",
            "Il formato che legge praticamente tutto (Smart TV anche vecchie, chiavette USB, Chromecast, PlayStation/Xbox, telefoni): " +
            "MP4 con video H.264 profilo High livello 4.1, al massimo 1920×1080 (un 4K viene ridotto), e audio AAC stereo. " +
            "Tracce audio e sottotitoli testuali restano, italiano per primo.",
            ".tv", UsesEncoder: true),
        new ConvertPresetOption(ConvertPreset.Mobile480, GroupDevices, "Chat (WhatsApp, Telegram) · 480p molto leggero",
            "Video H.264 al massimo 854×480 e audio AAC stereo 96 kbps, solo la traccia audio principale: file molto piccoli, " +
            "da mandare in chat o guardare con poca connessione. È un file in più: l'originale resta.",
            ".480p", CanReplace: false, UsesEncoder: true),
        new ConvertPresetOption(ConvertPreset.WebM, GroupDevices, "WebM · VP9 + Opus",
            "Formato aperto dei browser (Chrome, Firefox, Edge, Android): video VP9 e audio Opus, file più leggeri dell'H.264 a parità " +
            "di qualità. Sottotitoli testuali in WebVTT. Codifica lenta (solo processore).",
            ".vp9"),
        new ConvertPresetOption(ConvertPreset.Av1, GroupDevices, "AV1 · il più leggero (dispositivi recenti)",
            "Codec video di nuova generazione: circa metà dell'H.264 a parità di qualità. Lo riproducono Chrome, Firefox, Edge, Android " +
            "e le TV recenti; non i dispositivi vecchi. Con la scheda video (NVIDIA RTX 40, Intel Arc, AMD RX 7000) è veloce; " +
            "con il processore è molto lento. I file già AV1 vengono saltati.",
            ".av1", UsesEncoder: true),
        new ConvertPresetOption(ConvertPreset.AviXvid, GroupDevices, "Vecchi lettori DVD / USB · AVI Xvid + MP3",
            "Per lettori DVD da salotto e TV di qualche anno fa che leggono solo «DivX/Xvid»: AVI con video Xvid (al massimo 720 pixel " +
            "di larghezza) e audio MP3 stereo, solo la traccia principale, senza sottotitoli. È un file in più: l'originale resta.",
            ".xvid", CanReplace: false),

        // ---------------- Spazio e contenitore
        new ConvertPresetOption(ConvertPreset.HevcSmall, GroupSize, "Riduci dimensione · HEVC (H.265)",
            "Ricodifica il video in HEVC (circa metà dello spazio a parità di qualità); l'audio viene copiato se possibile. Adatto ad " +
            "archivio, TV e VLC, NON a tutti i player web (Firefox non lo riproduce). I file già HEVC vengono saltati. Lento con il processore.",
            ".hevc", UsesEncoder: true),
        new ConvertPresetOption(ConvertPreset.Mp4Remux, GroupSize, "Copia in MP4 (senza ricodifica)",
            "Video, audio e sottotitoli testuali passano in un MP4 così come sono, con l'indice in testa e l'italiano come prima traccia. " +
            "Qualche secondo per file. Se l'audio non può stare in un MP4 la conversione non riesce e l'originale resta com'è.",
            ".copia"),
        new ConvertPresetOption(ConvertPreset.MkvRemux, GroupSize, "Copia in MKV (senza ricodifica)",
            "Tutte le tracce (video, audio, sottotitoli anche immagine, capitoli) passano in un MKV così come sono, con l'italiano come " +
            "prima traccia audio. Utile per AVI/TS/MP4 da tenere in archivio o da leggere con VLC, Kodi, Plex. Qualche secondo per file.",
            ".copia"),

        // ---------------- Audio e sottotitoli
        new ConvertPresetOption(ConvertPreset.ExtractAudio, GroupExtract, "Estrai audio",
            "Salva una traccia audio (la scegli per ogni file nella colonna «Traccia»; all'inizio l'italiano) o tutte, accanto al video, " +
            "nel formato scelto qui sotto. Il video non viene toccato.",
            "", CanReplace: false, ProducesVideo: false, NeedsTrackChoice: true, ShowsAudioFormat: true),
        new ConvertPresetOption(ConvertPreset.SubtitlesSrt, GroupExtract, "Estrai sottotitoli · SRT",
            "Salva ogni sottotitolo testuale in un file .srt accanto al video (es. «Film.ita.srt», «Film.ita.forced.srt»). " +
            "I sottotitoli immagine (PGS, VobSub) non si possono convertire in testo e vengono saltati. Il video non viene toccato.",
            "", CanReplace: false, ProducesVideo: false),
        new ConvertPresetOption(ConvertPreset.EmbedSubtitles, GroupExtract, "Aggiungi sottotitoli al video (attivabili)",
            "Mette nel video i sottotitoli esterni (.srt, .ass, .vtt) come tracce che si attivano e disattivano dal player: quelli " +
            "accanto al video con lo stesso nome (es. «Film.ita.srt») vengono trovati da soli, oppure scegli un file con «Sottotitolo…». " +
            "Video e audio non vengono ricodificati (pochi secondi). Un MP4 resta MP4 (sottotitoli visibili anche nei player web che li " +
            "supportano), gli altri formati diventano MKV.",
            ".sub", NeedsTrackChoice: true),
        new ConvertPresetOption(ConvertPreset.BurnSubtitles, GroupExtract, "Imprimi sottotitoli nel video (sempre visibili)",
            "Disegna il sottotitolo scelto direttamente nell'immagine: si vede ovunque, anche nei player che non gestiscono i sottotitoli, " +
            "ma non si può più togliere. Va bene un file esterno (.srt, .ass, .vtt) o una traccia interna, anche immagine (PGS, VobSub). " +
            "Il video viene ricodificato in H.264 (MP4 per il web), l'audio sistemato come per il web.",
            ".subita", UsesEncoder: true, NeedsTrackChoice: true),
    };

    public static ConvertPresetOption For(ConvertPreset preset) => All.FirstOrDefault(o => o.Preset == preset) ?? All[0];

    /// <summary>Nome breve per la colonna "Profilo" della coda.</summary>
    public static string ShortName(ConvertPreset preset) => preset switch
    {
        ConvertPreset.WebAuto => "Web auto",
        ConvertPreset.WebH264 => "Web H.264",
        ConvertPreset.Web720 => "Web 720p",
        ConvertPreset.WebAudio => "Solo audio AAC",
        ConvertPreset.Mp4Remux => "Copia MP4",
        ConvertPreset.MkvRemux => "Copia MKV",
        ConvertPreset.HevcSmall => "HEVC",
        ConvertPreset.ExtractAudio => "Estrai audio",
        ConvertPreset.SubtitlesSrt => "Sottotitoli SRT",
        ConvertPreset.Compat1080 => "TV 1080p",
        ConvertPreset.Mobile480 => "Chat 480p",
        ConvertPreset.WebM => "WebM VP9",
        ConvertPreset.Av1 => "AV1",
        ConvertPreset.AviXvid => "AVI Xvid",
        ConvertPreset.EmbedSubtitles => "Aggiungi sub",
        ConvertPreset.BurnSubtitles => "Imprimi sub",
        _ => preset.ToString()
    };

    public static string AudioFormatName(AudioExtractFormat f) => f switch
    {
        AudioExtractFormat.Mp3 => "MP3 (192 kbps, si apre ovunque)",
        AudioExtractFormat.M4a => "M4A · AAC (192 kbps, Apple e telefoni)",
        AudioExtractFormat.Flac => "FLAC (senza perdita)",
        AudioExtractFormat.Wav => "WAV (non compresso, per il montaggio)",
        AudioExtractFormat.Original => "Originale (copia senza ricodifica, .mka)",
        _ => f.ToString()
    };

    public override string ToString() => Title;
}
