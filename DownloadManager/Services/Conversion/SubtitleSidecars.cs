using System.Text;
using DownloadManager.Models;

namespace DownloadManager.Services.Conversion;

/// <summary>
/// Sottotitoli esterni accanto a un video: stesso nome, eventualmente con lingua e "forced"
/// (es. «Film.srt», «Film.ita.srt», «Film.it.forced.ass»). Come li cercano VLC, Plex e Kodi.
/// </summary>
public static class SubtitleSidecars
{
    public static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".srt", ".ass", ".ssa", ".vtt" };

    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["it"] = "ita", ["ita"] = "ita", ["italian"] = "ita", ["italiano"] = "ita",
        ["en"] = "eng", ["eng"] = "eng", ["english"] = "eng", ["inglese"] = "eng",
        ["ja"] = "jpn", ["jp"] = "jpn", ["jpn"] = "jpn", ["japanese"] = "jpn", ["giapponese"] = "jpn",
        ["es"] = "spa", ["spa"] = "spa", ["spanish"] = "spa", ["fr"] = "fre", ["fre"] = "fre", ["fra"] = "fre", ["french"] = "fre",
        ["de"] = "ger", ["ger"] = "ger", ["deu"] = "ger", ["german"] = "ger", ["pt"] = "por", ["por"] = "por",
    };

    /// <summary>File di <paramref name="fileNames"/> (solo nomi, stessa cartella del video) che sono sottotitoli del video.</summary>
    public static List<ExternalSubtitle> Find(string videoPath, IEnumerable<string> fileNames, bool onServer)
    {
        int cut = videoPath.LastIndexOfAny(new[] { '/', '\\' });
        string dir = cut >= 0 ? videoPath[..(cut + 1)] : "";
        string stem = Path.GetFileNameWithoutExtension(videoPath[(cut + 1)..]);
        var list = new List<ExternalSubtitle>();
        foreach (var name in fileNames.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!Extensions.Contains(Path.GetExtension(name))) continue;
            var subStem = Path.GetFileNameWithoutExtension(name);
            string tail;
            if (subStem.Equals(stem, StringComparison.OrdinalIgnoreCase)) tail = "";
            else if (subStem.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)) tail = subStem[(stem.Length + 1)..];
            else continue;
            var (lang, forced) = Describe(tail);
            list.Add(new ExternalSubtitle(dir + name, onServer, lang, forced));
        }
        return list;
    }

    /// <summary>Lingua e "forced" dalle parti del nome dopo il titolo ("ita.forced" → ita, forced).</summary>
    public static (string Language, bool Forced) Describe(string tail)
    {
        string lang = "";
        bool forced = false;
        foreach (var part in tail.Split('.', '_', '-', ' '))
        {
            if (part.Equals("forced", StringComparison.OrdinalIgnoreCase) || part.Equals("forzati", StringComparison.OrdinalIgnoreCase)) forced = true;
            else if (lang.Length == 0 && Languages.TryGetValue(part, out var code)) lang = code;
        }
        return (lang, forced);
    }

    /// <summary>Etichetta per il menu: «Film.ita.srt (italiano, forced)».</summary>
    public static string Label(ExternalSubtitle s)
    {
        var parts = new List<string>();
        if (s.Language.Length > 0) parts.Add(Sftp.LanguageRules.Name(s.Language).ToLowerInvariant());
        if (s.Forced) parts.Add("forced");
        return parts.Count == 0 ? $"File: {s.FileName}" : $"File: {s.FileName} ({string.Join(", ", parts)})";
    }

    /// <summary>
    /// Copia un sottotitolo in UTF-8 (molti .srt italiani sono in Windows-1252 e le lettere accentate
    /// verrebbero rovinate). Restituisce il percorso del file scritto.
    /// </summary>
    public static string CopyAsUtf8(string source, string target)
    {
        var bytes = File.ReadAllBytes(source);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            text = Encoding.GetEncoding(1252).GetString(bytes);
        }
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        File.WriteAllText(target, text, new UTF8Encoding(false));
        return target;
    }
}
