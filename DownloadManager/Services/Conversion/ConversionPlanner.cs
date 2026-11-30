using DownloadManager.Models;
using DownloadManager.Services.Download;
using DownloadManager.Services.Sftp;

namespace DownloadManager.Services.Conversion;

/// <summary>Un tentativo di ffmpeg: argomenti tra "-i sorgente" e il file di uscita.</summary>
/// <param name="HwDecode">Decodifica con la scheda video ("-hwaccel auto" prima di "-i").</param>
public sealed record FfmpegAttempt(string Name, IReadOnlyList<string> Args, bool HwDecode = false);

/// <summary>Un file da produrre (un video convertito, un audio, oppure un file per traccia).</summary>
/// <param name="NameSuffix">Aggiunto al nome proposto (es. ".web") o, se <paramref name="PerTrack"/>, che identifica la traccia (es. ".ita").</param>
/// <param name="AlwaysSuffix">Il suffisso va messo sempre nel nome automatico (es. ".720p"), non solo per evitare un nome già usato.</param>
/// <param name="Format">Formato per "-f" (il file temporaneo ha un'altra estensione).</param>
/// <param name="PerTrack">Uno dei file di una traccia ciascuno: il suffisso resta anche con un nome scelto dall'utente.</param>
public sealed record PlannedOutput(string NameSuffix, string Extension, string Format,
    IReadOnlyList<FfmpegAttempt> Attempts, bool HasVideo, bool AlwaysSuffix = false, bool PerTrack = false);

/// <param name="SkipReason">Non serve fare nulla (es. "Già compatibile con il web"); null se c'è lavoro.</param>
/// <param name="Summary">Cosa verrà fatto, in breve (per la colonna Esito).</param>
public sealed record ConversionPlan(string? SkipReason, IReadOnlyList<PlannedOutput> Outputs, string Summary)
{
    public bool Skip => SkipReason != null;
    public static ConversionPlan Skipped(string reason) => new(reason, Array.Empty<PlannedOutput>(), reason);
}

/// <summary>File preparati dal convertitore prima del piano (sottotitoli esterni, già in UTF-8 sul PC).</summary>
/// <param name="EmbedFiles">Sottotitoli da aggiungere come tracce (percorsi del PC).</param>
/// <param name="BurnFile">Sottotitolo testuale da imprimere: nome del file nella cartella di lavoro di ffmpeg.</param>
/// <param name="BurnImageIndex">Sottotitolo immagine interno da imprimere (0:s:N).</param>
public sealed record PlanInputs(IReadOnlyList<ExternalSubtitle>? EmbedFiles = null, string? BurnFile = null, int? BurnImageIndex = null);

/// <summary>
/// Decide cosa fare di un file a partire dalle sue tracce (lette da ffprobe), senza eseguire nulla:
/// tutte le scelte di codec, tracce e tentativi stanno qui, così si possono verificare con i test.
/// </summary>
public static class ConversionPlanner
{
    /// <summary>Video che i browser riproducono (H.264 a 8 bit a parte, vedi <see cref="IsWebH264"/>).</summary>
    private static readonly HashSet<string> WebVideoOther = new(StringComparer.OrdinalIgnoreCase) { "vp9", "av1", "vp8" };

    /// <summary>Sottotitoli testuali: entrano nell'MP4 (mov_text) e si possono salvare in .srt.</summary>
    private static readonly HashSet<string> TextSubtitles = new(StringComparer.OrdinalIgnoreCase)
        { "subrip", "srt", "ass", "ssa", "mov_text", "webvtt", "text", "microdvd", "subviewer", "subviewer1", "jacosub", "sami", "realtext", "stl", "pjs", "mpl2", "vplayer" };

    /// <summary>Audio che un MP4 può contenere e che TV, telefoni e lettori riproducono (si copia).</summary>
    private static readonly HashSet<string> Mp4FriendlyAudio = new(StringComparer.OrdinalIgnoreCase)
        { "aac", "ac3", "eac3", "mp3", "alac", "opus" };

    private static readonly HashSet<string> Mp4Extensions = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".m4v" };

    /// <summary>Deinterlaccia solo i fotogrammi interlacciati (TV, DVD) e porta le dimensioni a numeri pari (richiesto da H.264 4:2:0).</summary>
    private const string BaseVideoFilter = "yadif=deint=interlaced,scale=trunc(iw/2)*2:trunc(ih/2)*2";

    private static string MaxSizeFilter(int w, int h) =>
        $"yadif=deint=interlaced,scale=w='min({w},iw)':h='min({h},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2";

    /// <summary>Al massimo 1280×720, proporzioni mantenute; i video più piccoli restano come sono.</summary>
    private static readonly string Scale720Filter = MaxSizeFilter(1280, 720);

    public static bool IsTextSubtitle(string codec) => TextSubtitles.Contains(codec);

    public static ConversionPlan Plan(IReadOnlyList<ProbedStream> streams, MediaLayout layout, string sourceExtension, ConvertOptions options,
        PlanInputs? inputs = null)
    {
        inputs ??= new PlanInputs();
        var video = streams.FirstOrDefault(s => s.Type == "video" && !s.IsAttachedPic);
        var audio = streams.Where(s => s.Type == "audio").ToList();
        var subs = streams.Where(s => s.Type == "subtitle").ToList();
        var textSubs = subs.Select((s, i) => (s, i)).Where(x => TextSubtitles.Contains(x.s.Codec)).Select(x => x.i).ToList();
        int imageSubs = subs.Count - textSubs.Count;

        switch (options.Preset)
        {
            case ConvertPreset.ExtractAudio: return PlanExtractAudio(audio, options);
            case ConvertPreset.SubtitlesSrt: return PlanSrt(subs, textSubs, imageSubs);
        }

        if (video == null) return ConversionPlan.Skipped("Nessuna traccia video");

        var order = ItalianFirstOrder(audio);
        bool reorder = order.Count > 0 && order[0] != 0;
        bool readyMp4 = Mp4Extensions.Contains(sourceExtension ?? "") && layout.Container == MediaContainer.Mp4 && layout.FastStart;
        var vcodec = video.Codec.ToLowerInvariant();
        bool isHevc = vcodec == "hevc";
        var enc = options.Encoder;

        return options.Preset switch
        {
            ConvertPreset.WebAuto => PlanWebAuto(options, video, audio, order, reorder, readyMp4, textSubs, imageSubs),
            ConvertPreset.WebH264 => PlanTranscode(enc, audio, order, textSubs, imageSubs, BaseVideoFilter, "192k", "Ricodifica completa H.264 + AAC", ".web"),
            ConvertPreset.Web720 => PlanTranscode(enc, audio, order, textSubs, imageSubs, Scale720Filter, "128k", "H.264 fino a 720p + AAC 128 kbps", ".720p", alwaysSuffix: true),
            ConvertPreset.Compat1080 => PlanTranscode(enc, audio, order, textSubs, imageSubs, MaxSizeFilter(1920, 1080), "192k", "H.264 livello 4.1 fino a 1080p + AAC", ".tv", level41: true),
            ConvertPreset.Mobile480 => PlanTranscode(enc, audio, order.Take(1).ToList(), textSubs, imageSubs, MaxSizeFilter(854, 480), "96k", "H.264 fino a 480p + AAC 96 kbps, solo l'audio principale", ".480p", alwaysSuffix: true, crf: 26),
            ConvertPreset.WebAudio => PlanWebAudio(audio, order, reorder, readyMp4, isHevc, textSubs, imageSubs),
            ConvertPreset.Mp4Remux => PlanRemux(audio, order, reorder, readyMp4, isHevc, textSubs, imageSubs),
            ConvertPreset.MkvRemux => PlanMkvRemux(audio, order, reorder, layout, sourceExtension ?? ""),
            ConvertPreset.HevcSmall => isHevc
                ? ConversionPlan.Skipped("Il video è già HEVC")
                : PlanCompressed(audio, order, textSubs, imageSubs, HevcEncoders(enc), "Video → HEVC", ".hevc"),
            ConvertPreset.Av1 => vcodec == "av1"
                ? ConversionPlan.Skipped("Il video è già AV1")
                : PlanCompressed(audio, order, textSubs, imageSubs, Av1Encoders(enc), "Video → AV1", ".av1"),
            ConvertPreset.WebM => PlanWebM(audio, order, textSubs, imageSubs),
            ConvertPreset.AviXvid => PlanXvid(audio, order),
            ConvertPreset.EmbedSubtitles => PlanEmbed(audio, order, subs, textSubs, layout, sourceExtension ?? "", isHevc, inputs),
            ConvertPreset.BurnSubtitles => PlanBurn(enc, streams, video, audio, order, inputs),
            _ => ConversionPlan.Skipped("Profilo sconosciuto")
        };
    }

    // ------------------------------------------------------------------ profili video

    private static ConversionPlan PlanWebAuto(ConvertOptions o, ProbedStream video, List<ProbedStream> audio, List<int> order,
        bool reorder, bool readyMp4, List<int> textSubs, int imageSubs)
    {
        var vcodec = video.Codec.ToLowerInvariant();
        bool isHevc = vcodec == "hevc";
        bool copyVideo = IsWebH264(video) || WebVideoOther.Contains(vcodec) || (isHevc && !o.HevcToH264);
        var audioPlan = order.Select(i => (Source: i, Copy: Mp4Remuxer.WebFriendlyAudio.Contains(audio[i].Codec))).ToList();
        bool audioOk = audioPlan.All(a => a.Copy);

        if (copyVideo && audioOk && !reorder && readyMp4)
            return ConversionPlan.Skipped("Già compatibile con il web");

        var parts = new List<string>();
        parts.Add(copyVideo ? $"video {WebStreamRules.Pretty(vcodec)} copiato" : $"video {VideoLabel(video)} → H.264");
        parts.Add(AudioSummary(audio, audioPlan));
        AddCommonNotes(parts, reorder, textSubs, imageSubs);
        var summary = Capitalize(string.Join(" · ", parts));

        var attempts = new List<FfmpegAttempt>();
        var audioArgs = AudioArgs(audioPlan, aacBitrate: "192k", webFilter: true);
        if (copyVideo)
            attempts.AddRange(WithAndWithoutSubs("video copiato", CopyVideoArgs(isHevc), audioArgs, order, textSubs));
        // Senza copia, o come ripiego se la copia non riesce (flusso video con errori, AVI con B-frame impacchettati…)
        foreach (var e in H264Encoders(o.Encoder))
            attempts.AddRange(WithAndWithoutSubs(e.Name, WithFilter(BaseVideoFilter, e.Args), audioArgs, order, textSubs, e.HwDecode));
        return Single(".web", attempts, summary);
    }

    private static ConversionPlan PlanTranscode(ConvertEncoder encoder, List<ProbedStream> audio, List<int> order, List<int> textSubs, int imageSubs,
        string filter, string bitrate, string title, string suffix, bool alwaysSuffix = false, bool level41 = false, int crf = 21)
    {
        var audioPlan = order.Select(i => (Source: i, Copy: false)).ToList();
        var audioArgs = AudioArgs(audioPlan, bitrate, webFilter: true);
        var attempts = new List<FfmpegAttempt>();
        foreach (var e in H264Encoders(encoder, crf, level41))
            attempts.AddRange(WithAndWithoutSubs(e.Name, WithFilter(filter, e.Args), audioArgs, order, textSubs, e.HwDecode));
        var parts = new List<string> { title };
        AddCommonNotes(parts, order.Count > 0 && order[0] != 0, textSubs, imageSubs);
        return Single(suffix, attempts, string.Join(" · ", parts), alwaysSuffix);
    }

    private static ConversionPlan PlanWebAudio(List<ProbedStream> audio, List<int> order, bool reorder, bool readyMp4, bool isHevc,
        List<int> textSubs, int imageSubs)
    {
        if (audio.Count == 0) return ConversionPlan.Skipped("Nessuna traccia audio");
        var audioPlan = order.Select(i => (Source: i, Copy: Mp4Remuxer.WebFriendlyAudio.Contains(audio[i].Codec))).ToList();
        if (audioPlan.All(a => a.Copy) && !reorder && readyMp4)
            return ConversionPlan.Skipped("Audio già compatibile con il web");

        var parts = new List<string> { "video copiato", AudioSummary(audio, audioPlan) };
        AddCommonNotes(parts, reorder, textSubs, imageSubs);
        var attempts = WithAndWithoutSubs("video copiato", CopyVideoArgs(isHevc), AudioArgs(audioPlan, "192k", webFilter: true), order, textSubs).ToList();
        return Single(".web", attempts, Capitalize(string.Join(" · ", parts)));
    }

    private static ConversionPlan PlanRemux(List<ProbedStream> audio, List<int> order, bool reorder, bool readyMp4, bool isHevc,
        List<int> textSubs, int imageSubs)
    {
        if (readyMp4 && !reorder) return ConversionPlan.Skipped("Già un MP4 pronto per lo streaming");
        var audioPlan = order.Select(i => (Source: i, Copy: true)).ToList();
        // Si ammettono anche gli audio che ffmpeg considera "sperimentali" nell'MP4 (es. TrueHD)
        var audioArgs = AudioArgs(audioPlan, "192k", webFilter: false).Concat(new[] { "-strict", "-2" }).ToArray();
        var parts = new List<string> { "Tutte le tracce copiate in MP4" };
        AddCommonNotes(parts, reorder, textSubs, imageSubs);
        var attempts = WithAndWithoutSubs("copia", CopyVideoArgs(isHevc), audioArgs, order, textSubs).ToList();
        return Single(".copia", attempts, string.Join(" · ", parts));
    }

    private static ConversionPlan PlanMkvRemux(List<ProbedStream> audio, List<int> order, bool reorder, MediaLayout layout, string ext)
    {
        if (layout.Container == MediaContainer.Matroska && ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase) && !reorder)
            return ConversionPlan.Skipped("Già un MKV");
        var args = new List<string> { "-map", "0:V" };
        args.AddRange(AudioTracks.MapArgs(order));
        // Sottotitoli (anche immagine), allegati (font) e capitoli: l'MKV tiene tutto
        args.AddRange(new[] { "-map", "0:s?", "-map", "0:t?", "-c", "copy", "-map_metadata", "0", "-map_chapters", "0" });
        var noSubs = new List<string> { "-map", "0:V" };
        noSubs.AddRange(AudioTracks.MapArgs(order));
        noSubs.AddRange(new[] { "-sn", "-c", "copy", "-map_metadata", "0" });
        var summary = "Tutte le tracce copiate in MKV" + (reorder ? " · italiano come prima traccia" : "");
        return new ConversionPlan(null, new[]
        {
            new PlannedOutput(".copia", ".mkv", "matroska", new[] { new FfmpegAttempt("copia", args), new FfmpegAttempt("copia (senza sottotitoli)", noSubs) }, HasVideo: true)
        }, summary);
    }

    /// <summary>HEVC o AV1: video ricodificato per occupare meno, audio copiato se possibile.</summary>
    private static ConversionPlan PlanCompressed(List<ProbedStream> audio, List<int> order, List<int> textSubs, int imageSubs,
        IEnumerable<FfmpegAttempt> encoders, string title, string suffix)
    {
        var audioPlan = order.Select(i => (Source: i, Copy: Mp4FriendlyAudio.Contains(audio[i].Codec))).ToList();
        var audioArgs = new List<string>();
        for (int j = 0; j < audioPlan.Count; j++)
        {
            if (audioPlan[j].Copy) audioArgs.AddRange(new[] { $"-c:a:{j}", "copy" });
            else audioArgs.AddRange(new[] { $"-c:a:{j}", "aac", $"-b:a:{j}", "256k" });
        }
        var attempts = new List<FfmpegAttempt>();
        foreach (var e in encoders)
            attempts.AddRange(WithAndWithoutSubs(e.Name, WithFilter(BaseVideoFilter, e.Args), audioArgs.ToArray(), order, textSubs, e.HwDecode));
        var parts = new List<string> { title, AudioSummary(audio, audioPlan) };
        AddCommonNotes(parts, order.Count > 0 && order[0] != 0, textSubs, imageSubs);
        return Single(suffix, attempts, string.Join(" · ", parts));
    }

    private static ConversionPlan PlanWebM(List<ProbedStream> audio, List<int> order, List<int> textSubs, int imageSubs)
    {
        var video = new[] { "-vf", BaseVideoFilter, "-c:v", "libvpx-vp9", "-crf", "32", "-b:v", "0", "-row-mt", "1",
                            "-deadline", "good", "-cpu-used", "4", "-pix_fmt", "yuv420p" };
        var audioArgs = new List<string>();
        for (int j = 0; j < order.Count; j++)
            audioArgs.AddRange(new[] { $"-c:a:{j}", "libopus", $"-b:a:{j}", "128k", $"-filter:a:{j}", VideoTranscoder.AudioFilter });
        var attempts = new List<FfmpegAttempt>();
        var common = new List<string> { "-map", "0:V:0" };
        common.AddRange(AudioTracks.MapArgs(order));
        if (textSubs.Count > 0)
        {
            var withSubs = new List<string>(common);
            foreach (var i in textSubs) withSubs.AddRange(new[] { "-map", $"0:s:{i}" });
            withSubs.AddRange(new[] { "-c:s", "webvtt" });
            withSubs.AddRange(video);
            withSubs.AddRange(audioArgs);
            withSubs.AddRange(new[] { "-map_metadata", "0" });
            attempts.Add(new FfmpegAttempt("VP9", withSubs));
        }
        var noSubs = new List<string>(common) { "-sn" };
        noSubs.AddRange(video);
        noSubs.AddRange(audioArgs);
        noSubs.AddRange(new[] { "-map_metadata", "0" });
        attempts.Add(new FfmpegAttempt(textSubs.Count > 0 ? "VP9 (senza sottotitoli)" : "VP9", noSubs));
        var parts = new List<string> { "Video → VP9", order.Count > 0 ? "audio → Opus" : "nessun audio" };
        AddCommonNotes(parts, order.Count > 0 && order[0] != 0, textSubs, imageSubs);
        return new ConversionPlan(null, new[] { new PlannedOutput(".vp9", ".webm", "webm", attempts, HasVideo: true) }, string.Join(" · ", parts));
    }

    private static ConversionPlan PlanXvid(List<ProbedStream> audio, List<int> order)
    {
        const string filter = "yadif=deint=interlaced,scale=w='min(720,iw)':h=-2";
        var common = new List<string> { "-map", "0:V:0" };
        if (order.Count > 0) common.AddRange(new[] { "-map", $"0:a:{order[0]}", "-c:a", "libmp3lame", "-b:a", "160k", "-ac", "2", "-ar", "48000" });
        common.AddRange(new[] { "-sn", "-dn", "-vf", filter, "-vtag", "XVID", "-pix_fmt", "yuv420p" });
        var attempts = new[]
        {
            new FfmpegAttempt("Xvid", common.Concat(new[] { "-c:v", "libxvid", "-q:v", "4", "-g", "250", "-bf", "2" }).ToArray()),
            new FfmpegAttempt("MPEG-4", common.Concat(new[] { "-c:v", "mpeg4", "-q:v", "4", "-g", "250", "-bf", "2" }).ToArray()),
        };
        return new ConversionPlan(null, new[] { new PlannedOutput(".xvid", ".avi", "avi", attempts, HasVideo: true, AlwaysSuffix: true) },
            "Video → Xvid (max 720 px) · audio principale → MP3");
    }

    // ------------------------------------------------------------------ sottotitoli nel video

    private static ConversionPlan PlanEmbed(List<ProbedStream> audio, List<int> order, List<ProbedStream> subs, List<int> textSubs,
        MediaLayout layout, string ext, bool isHevc, PlanInputs inputs)
    {
        var files = inputs.EmbedFiles ?? Array.Empty<ExternalSubtitle>();
        if (files.Count == 0) return ConversionPlan.Skipped("Nessun sottotitolo esterno trovato (scegline uno con «Sottotitolo…»)");

        // Un MP4 resta MP4 (sottotitoli mov_text); il resto diventa MKV (tiene tutto senza conversioni)
        bool mp4 = Mp4Extensions.Contains(ext) && layout.Container == MediaContainer.Mp4;
        var args = new List<string>();
        foreach (var f in files) args.AddRange(new[] { "-i", f.Path });
        args.AddRange(new[] { "-map", "0:V" });
        args.AddRange(AudioTracks.MapArgs(order));
        int existing;
        if (mp4)
        {
            foreach (var i in textSubs) args.AddRange(new[] { "-map", $"0:s:{i}" });
            existing = textSubs.Count;
        }
        else
        {
            args.AddRange(new[] { "-map", "0:s?", "-map", "0:t?" });
            existing = subs.Count;
        }
        for (int k = 0; k < files.Count; k++) args.AddRange(new[] { "-map", $"{k + 1}:0" });
        args.AddRange(new[] { "-c:v", "copy", "-c:a", "copy" });
        args.AddRange(mp4 ? new[] { "-c:s", "mov_text" } : new[] { "-c:s", "copy", "-c:t", "copy" });
        if (mp4 && isHevc) args.AddRange(new[] { "-tag:v", "hvc1" });
        for (int k = 0; k < files.Count; k++)
        {
            int idx = existing + k;
            if (files[k].Language.Length > 0) args.AddRange(new[] { $"-metadata:s:s:{idx}", $"language={files[k].Language}" });
            args.AddRange(new[] { $"-disposition:s:{idx}", files[k].Forced ? "forced" : (k == 0 && existing == 0 ? "default" : "0") });
        }
        args.AddRange(new[] { "-map_metadata", "0" });
        if (mp4) args.AddRange(new[] { "-movflags", "+faststart", "-strict", "-2" });

        // Ripiego per l'MKV: se un .ass/.vtt non si copia, si converte in SRT
        var attempts = new List<FfmpegAttempt> { new("aggiunta sottotitoli", args) };
        if (!mp4)
        {
            var srt = args.ToList();
            int i = srt.IndexOf("-c:s");
            srt[i + 1] = "srt";
            attempts.Add(new FfmpegAttempt("aggiunta sottotitoli (in SRT)", srt));
        }
        var names = string.Join(", ", files.Select(f => f.FileName));
        return new ConversionPlan(null, new[] { new PlannedOutput(".sub", mp4 ? ".mp4" : ".mkv", mp4 ? "mp4" : "matroska", attempts, HasVideo: true) },
            $"Aggiunti {files.Count} sottotitoli ({names}) · video e audio copiati · {(mp4 ? "MP4" : "MKV")}");
    }

    private static ConversionPlan PlanBurn(ConvertEncoder encoder, IReadOnlyList<ProbedStream> streams, ProbedStream video,
        List<ProbedStream> audio, List<int> order, PlanInputs inputs)
    {
        if (inputs.BurnFile == null && inputs.BurnImageIndex == null)
            return ConversionPlan.Skipped("Nessun sottotitolo da imprimere");

        var audioPlan = order.Select(i => (Source: i, Copy: Mp4Remuxer.WebFriendlyAudio.Contains(audio[i].Codec))).ToList();
        var audioArgs = AudioArgs(audioPlan, "192k", webFilter: true);
        var attempts = new List<FfmpegAttempt>();
        foreach (var e in H264Encoders(encoder))
        {
            var a = new List<string>();
            if (inputs.BurnFile != null)
            {
                // Il file è nella cartella di lavoro di ffmpeg: nessun problema con ":" e "\" dei percorsi Windows
                a.AddRange(new[] { "-map", "0:V:0", "-vf", $"{BaseVideoFilter},subtitles=filename={inputs.BurnFile}" });
            }
            else
            {
                int vIdx = streams.Where(s => s.Type == "video").ToList().IndexOf(video);
                a.AddRange(new[] { "-filter_complex", $"[0:v:{vIdx}][0:s:{inputs.BurnImageIndex}]overlay=eof_action=pass,{BaseVideoFilter}[v]", "-map", "[v]" });
            }
            a.AddRange(AudioTracks.MapArgs(order));
            a.Add("-sn");
            a.AddRange(e.Args);
            a.AddRange(audioArgs);
            a.AddRange(new[] { "-map_metadata", "0", "-movflags", "+faststart" });
            attempts.Add(new FfmpegAttempt(e.Name, a, e.HwDecode));
        }
        var what = inputs.BurnFile != null ? "sottotitolo impresso" : "sottotitolo immagine impresso";
        return new ConversionPlan(null, new[] { new PlannedOutput(".subita", ".mp4", "mp4", attempts, HasVideo: true) },
            $"Video → H.264 con {what} · {AudioSummary(audio, audioPlan)}");
    }

    /// <summary>
    /// Sottotitolo da imprimere: quello scelto, altrimenti un file esterno (italiano per primo), altrimenti
    /// una traccia interna italiana (non forced prima), altrimenti la prima. Null se non ce ne sono.
    /// </summary>
    public static TrackChoice? ChooseBurnSubtitle(IReadOnlyList<ProbedStream> streams, TrackChoice? chosen, IReadOnlyList<ExternalSubtitle> externals)
    {
        var subs = streams.Where(s => s.Type == "subtitle").ToList();
        if (chosen?.External != null) return chosen;
        if (chosen?.InternalIndex is int idx && idx < subs.Count) return chosen with { IsImage = !IsTextSubtitle(subs[idx].Codec) };
        if (externals.Count > 0)
        {
            var ext = externals.FirstOrDefault(e => e.Language == "ita" && !e.Forced) ?? externals.FirstOrDefault(e => e.Language == "ita") ?? externals[0];
            return new TrackChoice(SubtitleSidecars.Label(ext), External: ext);
        }
        if (subs.Count == 0) return null;
        int best = subs.FindIndex(s => AudioTracks.IsItalian(s.Language, s.Title) && !s.IsForced);
        if (best < 0) best = subs.FindIndex(s => AudioTracks.IsItalian(s.Language, s.Title));
        if (best < 0) best = 0;
        return new TrackChoice(SubtitleLabel(subs[best], best), InternalIndex: best, IsImage: !IsTextSubtitle(subs[best].Codec));
    }

    /// <summary>Sottotitoli esterni da aggiungere: quello scelto, oppure tutti quelli trovati.</summary>
    public static IReadOnlyList<ExternalSubtitle> ChooseEmbedSubtitles(TrackChoice? chosen, IReadOnlyList<ExternalSubtitle> externals) =>
        chosen?.External is { } one ? new[] { one } : externals;

    public static string SubtitleLabel(ProbedStream s, int index)
    {
        var lang = LanguageRules.IsUndefined(s.Language) ? "lingua non indicata" : LanguageRules.Name(s.Language).ToLowerInvariant();
        var kind = IsTextSubtitle(s.Codec) ? WebStreamRules.Pretty(s.Codec) : $"immagine {WebStreamRules.Pretty(s.Codec)}";
        var title = string.IsNullOrWhiteSpace(s.Title) ? "" : $" «{s.Title}»";
        return $"Interno {index + 1}: {lang}{(s.IsForced ? ", forced" : "")} ({kind}){title}";
    }

    public static string AudioLabel(ProbedStream a, int index)
    {
        var lang = LanguageRules.IsUndefined(a.Language) ? "lingua non indicata" : LanguageRules.Name(a.Language).ToLowerInvariant();
        var ch = a.Channels switch { 1 => " mono", 2 => " stereo", 6 => " 5.1", 8 => " 7.1", > 0 => $" {a.Channels} canali", _ => "" };
        var title = string.IsNullOrWhiteSpace(a.Title) ? "" : $" «{a.Title}»";
        return $"Traccia {index + 1}: {lang} · {WebStreamRules.Pretty(a.Codec)}{ch}{title}";
    }

    // ------------------------------------------------------------------ estrazioni

    private static ConversionPlan PlanExtractAudio(List<ProbedStream> audio, ConvertOptions o)
    {
        if (audio.Count == 0) return ConversionPlan.Skipped("Nessuna traccia audio");
        var (ext, format, codecArgs, label) = o.AudioFormat switch
        {
            AudioExtractFormat.M4a => (".m4a", "mp4", new[] { "-c:a", "aac", "-b:a", "192k", "-ac", "2" }, "M4A"),
            AudioExtractFormat.Flac => (".flac", "flac", new[] { "-c:a", "flac" }, "FLAC"),
            AudioExtractFormat.Wav => (".wav", "wav", new[] { "-c:a", "pcm_s16le" }, "WAV"),
            AudioExtractFormat.Original => (".mka", "matroska", new[] { "-c:a", "copy" }, "MKA (copia)"),
            _ => (".mp3", "mp3", new[] { "-c:a", "libmp3lame", "-b:a", "192k", "-ac", "2" }, "MP3"),
        };

        List<int> tracks;
        if (o.Track?.All == true) tracks = Enumerable.Range(0, audio.Count).ToList();
        else if (o.Track?.InternalIndex is int i && i >= 0 && i < audio.Count) tracks = new List<int> { i };
        else tracks = new List<int> { ItalianFirstOrder(audio)[0] };

        bool many = tracks.Count > 1;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outputs = new List<PlannedOutput>();
        foreach (var t in tracks)
        {
            string suffix = "";
            if (many)
            {
                suffix = "." + (LanguageRules.IsUndefined(audio[t].Language) ? "und" : audio[t].Language.ToLowerInvariant());
                if (!used.Add(suffix)) { suffix += $".{t + 1}"; used.Add(suffix); }
            }
            var args = new[] { "-map", $"0:a:{t}", "-vn", "-sn", "-dn" }.Concat(codecArgs).Concat(new[] { "-map_metadata", "0" }).ToArray();
            outputs.Add(new PlannedOutput(suffix, ext, format, new[] { new FfmpegAttempt(label, args) }, HasVideo: false, AlwaysSuffix: many, PerTrack: many));
        }
        var desc = many
            ? $"{tracks.Count} tracce audio → {label}"
            : $"{AudioLabel(audio[tracks[0]], tracks[0]).Replace("Traccia", "Audio traccia")} → {label}";
        return new ConversionPlan(null, outputs, desc);
    }

    private static ConversionPlan PlanSrt(List<ProbedStream> subs, List<int> textSubs, int imageSubs)
    {
        if (textSubs.Count == 0)
            return ConversionPlan.Skipped(imageSubs > 0
                ? $"Solo sottotitoli immagine ({imageSubs}): non convertibili in testo"
                : "Nessun sottotitolo");

        var outputs = new List<PlannedOutput>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in textSubs)
        {
            var s = subs[i];
            var lang = LanguageRules.IsUndefined(s.Language) ? "und" : s.Language.ToLowerInvariant();
            var suffix = "." + lang + (s.IsForced ? ".forced" : "");
            // Due tracce con la stessa lingua: la seconda prende il numero
            if (!used.Add(suffix)) { suffix += $".{i + 1}"; used.Add(suffix); }
            var args = new[] { "-map", $"0:s:{i}", "-vn", "-an", "-dn", "-c:s", "srt" };
            outputs.Add(new PlannedOutput(suffix, ".srt", "srt", new[] { new FfmpegAttempt("SRT", args) }, HasVideo: false, AlwaysSuffix: true, PerTrack: true));
        }
        var note = imageSubs > 0 ? $" ({imageSubs} immagine saltati)" : "";
        return new ConversionPlan(null, outputs, $"{textSubs.Count} sottotitoli in SRT{note}");
    }

    // ------------------------------------------------------------------ mattoni

    private static ConversionPlan Single(string suffix, List<FfmpegAttempt> attempts, string summary, bool alwaysSuffix = false) =>
        new(null, new[] { new PlannedOutput(suffix, ".mp4", "mp4", attempts, HasVideo: true, AlwaysSuffix: alwaysSuffix) }, summary);

    /// <summary>Tracce audio nell'ordine d'uscita: l'italiano per primo, le altre come nel file.</summary>
    public static List<int> ItalianFirstOrder(IReadOnlyList<ProbedStream> audio)
    {
        var order = Enumerable.Range(0, audio.Count).ToList();
        var ita = audio.Select((a, i) => (a, i)).FirstOrDefault(x => AudioTracks.IsItalian(x.a.Language, x.a.Title), (null!, -1)).Item2;
        if (ita > 0) { order.Remove(ita); order.Insert(0, ita); }
        return order;
    }

    /// <summary>H.264 a 8 bit 4:2:0: l'unico che tutti i browser decodificano.</summary>
    public static bool IsWebH264(ProbedStream v) =>
        v.Codec.Equals("h264", StringComparison.OrdinalIgnoreCase) &&
        !v.Profile.Contains("10", StringComparison.Ordinal) &&
        !v.Profile.Contains("4:2:2", StringComparison.Ordinal) &&
        !v.Profile.Contains("4:4:4", StringComparison.Ordinal) &&
        !v.PixFmt.Contains("10", StringComparison.Ordinal) &&
        !v.PixFmt.Contains("422", StringComparison.Ordinal) &&
        !v.PixFmt.Contains("444", StringComparison.Ordinal);

    private static string VideoLabel(ProbedStream v) =>
        v.Codec.Equals("h264", StringComparison.OrdinalIgnoreCase) ? "H.264 10-bit" : WebStreamRules.Pretty(v.Codec);

    private static string[] CopyVideoArgs(bool isHevc) =>
        isHevc ? new[] { "-c:v", "copy", "-tag:v", "hvc1" } : new[] { "-c:v", "copy" };

    private static string[] WithFilter(string filter, IReadOnlyList<string> encoderArgs) =>
        new[] { "-vf", filter }.Concat(encoderArgs).ToArray();

    private static string[] AudioArgs(List<(int Source, bool Copy)> plan, string aacBitrate, bool webFilter)
    {
        var args = new List<string>();
        for (int j = 0; j < plan.Count; j++)
        {
            if (plan[j].Copy) { args.AddRange(new[] { $"-c:a:{j}", "copy" }); continue; }
            args.AddRange(new[] { $"-c:a:{j}", "aac", $"-b:a:{j}", aacBitrate });
            if (webFilter) args.AddRange(new[] { $"-filter:a:{j}", VideoTranscoder.AudioFilter });
        }
        return args.ToArray();
    }

    /// <summary>Tentativo con i sottotitoli testuali (mov_text) e, se non riesce, senza.</summary>
    private static IEnumerable<FfmpegAttempt> WithAndWithoutSubs(string name, IReadOnlyList<string> videoArgs, IReadOnlyList<string> audioArgs,
        List<int> audioOrder, List<int> textSubs, bool hwDecode = false)
    {
        var common = new List<string> { "-map", "0:V:0" };
        common.AddRange(AudioTracks.MapArgs(audioOrder));
        if (textSubs.Count > 0)
        {
            var withSubs = new List<string>(common);
            foreach (var i in textSubs) withSubs.AddRange(new[] { "-map", $"0:s:{i}" });
            withSubs.AddRange(new[] { "-c:s", "mov_text" });
            withSubs.AddRange(videoArgs);
            withSubs.AddRange(audioArgs);
            withSubs.AddRange(new[] { "-map_metadata", "0", "-movflags", "+faststart" });
            yield return new FfmpegAttempt(name, withSubs, hwDecode);
        }
        var noSubs = new List<string>(common) { "-sn" };
        noSubs.AddRange(videoArgs);
        noSubs.AddRange(audioArgs);
        noSubs.AddRange(new[] { "-map_metadata", "0", "-movflags", "+faststart" });
        yield return new FfmpegAttempt(textSubs.Count > 0 ? name + " (senza sottotitoli)" : name, noSubs, hwDecode);
    }

    /// <summary>Codificatori H.264 (solo gli argomenti del codificatore, il filtro lo aggiunge chi chiama).</summary>
    private static IEnumerable<FfmpegAttempt> H264Encoders(ConvertEncoder encoder, int crf = 21, bool level41 = false)
    {
        string[] Common(string pixFmt) => level41
            ? new[] { "-profile:v", "high", "-level:v", "4.1", "-pix_fmt", pixFmt }
            : new[] { "-profile:v", "high", "-pix_fmt", pixFmt };
        string q = crf.ToString(), q1 = (crf + 1).ToString(), q2 = (crf + 2).ToString();
        if (encoder == ConvertEncoder.Gpu)
        {
            yield return new FfmpegAttempt("scheda NVIDIA",
                new[] { "-c:v", "h264_nvenc", "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-cq", q, "-b:v", "0" }.Concat(Common("yuv420p")).ToArray(), HwDecode: true);
            yield return new FfmpegAttempt("scheda Intel",
                new[] { "-c:v", "h264_qsv", "-preset", "medium", "-global_quality", q1 }.Concat(Common("nv12")).ToArray());
            yield return new FfmpegAttempt("scheda AMD",
                new[] { "-c:v", "h264_amf", "-quality", "balanced", "-rc", "cqp", "-qp_i", q, "-qp_p", q2 }.Concat(Common("yuv420p")).ToArray());
        }
        yield return new FfmpegAttempt("processore",
            new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", q }.Concat(Common("yuv420p")).ToArray());
    }

    private static IEnumerable<FfmpegAttempt> HevcEncoders(ConvertEncoder encoder)
    {
        string[] Common(string pixFmt) => new[] { "-pix_fmt", pixFmt, "-tag:v", "hvc1" };
        if (encoder == ConvertEncoder.Gpu)
        {
            yield return new FfmpegAttempt("scheda NVIDIA",
                new[] { "-c:v", "hevc_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "28", "-b:v", "0" }.Concat(Common("yuv420p")).ToArray(), HwDecode: true);
            yield return new FfmpegAttempt("scheda Intel",
                new[] { "-c:v", "hevc_qsv", "-preset", "medium", "-global_quality", "27" }.Concat(Common("nv12")).ToArray());
            yield return new FfmpegAttempt("scheda AMD",
                new[] { "-c:v", "hevc_amf", "-quality", "balanced", "-rc", "cqp", "-qp_i", "26", "-qp_p", "28" }.Concat(Common("yuv420p")).ToArray());
        }
        yield return new FfmpegAttempt("processore",
            new[] { "-c:v", "libx265", "-preset", "medium", "-crf", "26", "-x265-params", "log-level=error" }.Concat(Common("yuv420p")).ToArray());
    }

    private static IEnumerable<FfmpegAttempt> Av1Encoders(ConvertEncoder encoder)
    {
        if (encoder == ConvertEncoder.Gpu)
        {
            yield return new FfmpegAttempt("scheda NVIDIA",
                new[] { "-c:v", "av1_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "30", "-b:v", "0", "-pix_fmt", "yuv420p" }, HwDecode: true);
            yield return new FfmpegAttempt("scheda Intel", new[] { "-c:v", "av1_qsv", "-preset", "medium", "-global_quality", "30", "-pix_fmt", "nv12" });
            yield return new FfmpegAttempt("scheda AMD", new[] { "-c:v", "av1_amf", "-quality", "balanced", "-rc", "cqp", "-qp_i", "30", "-qp_p", "32", "-pix_fmt", "yuv420p" });
        }
        yield return new FfmpegAttempt("processore",
            new[] { "-c:v", "libaom-av1", "-crf", "32", "-b:v", "0", "-cpu-used", "6", "-row-mt", "1", "-tiles", "2x2", "-pix_fmt", "yuv420p" });
    }

    private static string AudioSummary(List<ProbedStream> audio, List<(int Source, bool Copy)> plan)
    {
        if (plan.Count == 0) return "nessun audio";
        var converted = plan.Where(p => !p.Copy).Select(p => WebStreamRules.Pretty(audio[p.Source].Codec)).Distinct().ToList();
        if (converted.Count == 0) return plan.Count == 1 ? "audio copiato" : $"{plan.Count} tracce audio copiate";
        return $"audio {string.Join("/", converted)} → AAC";
    }

    private static void AddCommonNotes(List<string> parts, bool reorder, List<int> textSubs, int imageSubs)
    {
        if (reorder) parts.Add("italiano come prima traccia");
        if (textSubs.Count > 0) parts.Add(textSubs.Count == 1 ? "1 sottotitolo" : $"{textSubs.Count} sottotitoli");
        if (imageSubs > 0) parts.Add(imageSubs == 1 ? "1 sottotitolo immagine escluso" : $"{imageSubs} sottotitoli immagine esclusi");
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
