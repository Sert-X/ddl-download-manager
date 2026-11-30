using DownloadManager.Models;

namespace DownloadManager.Services.Conversion;

/// <summary>Dove va il file convertito e cosa fare dell'originale.</summary>
/// <param name="Path">Percorso finale del file convertito.</param>
/// <param name="ReplacesInPlace">Ha lo stesso percorso dell'originale: lo sostituisce.</param>
/// <param name="DeleteSource">L'originale (con un altro nome, es. .mkv) va tolto dopo la verifica.</param>
/// <param name="Note">Spiegazione se la scelta dell'utente non è stata possibile (es. nome già usato).</param>
public sealed record OutputTarget(string Path, bool ReplacesInPlace, bool DeleteSource, string? Note = null);

/// <summary>
/// Nomi dei file convertiti. Non sovrascrive mai un file che non sia l'originale. Funziona con percorsi
/// del PC e del server ("/"): l'esistenza di un file si chiede a <c>exists</c>.
/// </summary>
public static class OutputNaming
{
    private static readonly string[] ReservedNames =
        { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3" };

    /// <summary>
    /// Nome proposto per il file convertito (senza estensione): con "Tieni l'originale" deve essere diverso
    /// dall'originale (si aggiunge il suffisso del profilo, es. «Film.web»); sostituendo resta quello dell'originale.
    /// </summary>
    public static string SuggestStem(string sourcePath, ConvertOptions options)
    {
        var stem = StemOf(sourcePath);
        var preset = ConvertPresetOption.For(options.Preset);
        if (!preset.ProducesVideo) return stem;
        return options.EffectiveReplace ? stem : stem + (string.IsNullOrEmpty(options.NameSuffix) ? preset.DefaultSuffix : options.NameSuffix);
    }

    /// <summary>Problema del suffisso scelto dall'utente, null se va bene.</summary>
    public static string? ValidateSuffix(string? suffix)
    {
        if (string.IsNullOrWhiteSpace(suffix)) return "Il suffisso non può essere vuoto: il nome resterebbe uguale all'originale";
        if (suffix.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || suffix.Contains('/') || suffix.Contains('\\'))
            return "Il suffisso contiene caratteri non ammessi (\\ / : * ? \" < > |)";
        if (suffix.EndsWith('.') || suffix.EndsWith(' ')) return "Il suffisso non può finire con uno spazio o un punto";
        if (suffix.Length > 50) return "Il suffisso è troppo lungo (al massimo 50 caratteri)";
        return null;
    }

    public static string StemOf(string path) =>
        System.IO.Path.GetFileNameWithoutExtension(path[(path.LastIndexOfAny(new[] { '/', '\\' }) + 1)..]);

    /// <summary>
    /// Problema del nome scelto dall'utente, null se va bene. Con "Tieni l'originale" un video non può avere
    /// lo stesso nome dell'originale (si confonderebbero i due file).
    /// </summary>
    public static string? ValidateStem(string? stem, string sourcePath, ConvertOptions options)
    {
        if (string.IsNullOrWhiteSpace(stem)) return "Scrivi il nome del file convertito";
        if (stem.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || stem.Contains('/') || stem.Contains('\\'))
            return "Il nome contiene caratteri non ammessi (\\ / : * ? \" < > |)";
        if (stem.EndsWith('.') || stem.EndsWith(' ') || stem.StartsWith(' ')) return "Il nome non può iniziare o finire con uno spazio o un punto";
        if (stem.Length > 200) return "Il nome è troppo lungo";
        if (ReservedNames.Contains(stem.Split('.')[0], StringComparer.OrdinalIgnoreCase)) return $"«{stem}» è un nome riservato di Windows";
        if (ConvertPresetOption.For(options.Preset).ProducesVideo && !options.EffectiveReplace
            && string.Equals(stem.Trim(), StemOf(sourcePath), StringComparison.OrdinalIgnoreCase))
            return "Con «Tieni l'originale» il nome deve essere diverso da quello dell'originale";
        return null;
    }

    /// <summary>Percorso finale con il nome scelto dall'utente (per i file di una traccia ciascuno resta il suffisso della traccia).</summary>
    /// <exception cref="ConvertException">Nome non valido o già usato da un altro file.</exception>
    public static OutputTarget ResolveCustom(string source, PlannedOutput output, string stem, ConvertOptions options, Func<string, bool> exists)
    {
        var problem = ValidateStem(stem, source, options);
        if (problem != null) throw new ConvertException(problem);
        var (join, same) = PathHelpers(source);
        var target = join(stem.Trim() + (output.PerTrack ? output.NameSuffix : "") + output.Extension);
        if (same(target, source))
        {
            if (!options.EffectiveReplace) throw new ConvertException("Il file convertito avrebbe lo stesso nome dell'originale");
            return new OutputTarget(target, ReplacesInPlace: true, DeleteSource: false);
        }
        if (exists(target))
            throw new ConvertException($"Esiste già un file «{System.IO.Path.GetFileName(target.Replace('/', '\\'))}»: scegli un altro nome");
        return new OutputTarget(target, ReplacesInPlace: false, DeleteSource: options.EffectiveReplace && output.HasVideo);
    }

    /// <summary>Nome automatico: non sovrascrive mai, aggiunge il suffisso del profilo e poi un numero.</summary>
    public static OutputTarget Resolve(string source, PlannedOutput output, bool replaceOriginal, Func<string, bool> exists)
    {
        var (join, same) = PathHelpers(source);
        string stem = StemOf(source);

        if (replaceOriginal && !output.AlwaysSuffix)
        {
            var target = join(stem + output.Extension);
            if (same(target, source)) return new OutputTarget(target, ReplacesInPlace: true, DeleteSource: false);
            if (!exists(target)) return new OutputTarget(target, ReplacesInPlace: false, DeleteSource: true);
            // Es. Film.mkv → Film.mp4, ma Film.mp4 c'è già: si tengono entrambi
            var kept = FreeName(join, stem, output, exists, source, same);
            return new OutputTarget(kept, false, false,
                $"«{stem}{output.Extension}» esisteva già: salvato come «{System.IO.Path.GetFileName(kept.Replace('/', System.IO.Path.DirectorySeparatorChar))}», l'originale resta");
        }

        if (!output.AlwaysSuffix)
        {
            var plain = join(stem + output.Extension);
            if (!same(plain, source) && !exists(plain)) return new OutputTarget(plain, false, false);
        }
        return new OutputTarget(FreeName(join, stem, output, exists, source, same), false, false);
    }

    private static (Func<string, string> Join, Func<string, string, bool> Same) PathHelpers(string source)
    {
        char sep = source.Contains('/') && !source.Contains('\\') ? '/' : System.IO.Path.DirectorySeparatorChar;
        int cut = source.LastIndexOfAny(new[] { '/', '\\' });
        string dir = cut >= 0 ? source[..cut] : "";
        // cut == 0: file nella radice del server ("/Film.mkv"), la "/" iniziale va tenuta
        string Join(string name) => cut < 0 ? name : dir + sep + name;
        bool Same(string a, string b) => string.Equals(a, b, sep == '/' ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        return (Join, Same);
    }

    private static string FreeName(Func<string, string> join, string stem, PlannedOutput output, Func<string, bool> exists,
        string source, Func<string, string, bool> same)
    {
        var baseName = stem + output.NameSuffix;
        var candidate = join(baseName + output.Extension);
        for (int n = 2; (same(candidate, source) || exists(candidate)) && n < 1000; n++)
            candidate = join($"{baseName} ({n}){output.Extension}");
        // Mai restituire un nome già usato: meglio non convertire che sovrascrivere
        if (same(candidate, source) || exists(candidate)) throw new ConvertException($"Nessun nome libero per «{baseName}{output.Extension}»");
        return candidate;
    }
}
