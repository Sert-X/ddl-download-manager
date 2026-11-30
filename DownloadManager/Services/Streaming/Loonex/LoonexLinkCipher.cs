using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager.Services.Streaming.Loonex;

/// <summary>
/// Cifratura dei link degli episodi di Loonex. Il sito mette il link vero in un attributo (es.
/// data-lx-play) cifrato con XOR: chiave a 32 byte derivata da data-s (FNV) più un termine
/// "(i * A + B) &amp; 0xFF". Nome dell'attributo e costanti cambiano ogni tanto (prima data-lx-watch con
/// 11/37, poi data-lx-play con 19/53): si leggono dallo script della pagina e, se non si trovano, si
/// provano le varianti conosciute. Un link si accetta solo se decodificato è un percorso valido.
/// </summary>
public sealed record LoonexLinkCipher(string Attribute, int KeyMul, int KeyAdd, int MixMul, int MixAdd)
{
    private const uint FnvPrime = 0x01000193u;

    /// <summary>Varianti viste sul sito, dalla più recente.</summary>
    public static readonly IReadOnlyList<LoonexLinkCipher> Known = new[]
    {
        new LoonexLinkCipher("data-lx-stream", 167, 103, 31, 97),
        new LoonexLinkCipher("data-lx-play", 109, 89, 19, 53),
        new LoonexLinkCipher("data-lx-watch", 109, 89, 11, 37),
    };

    private static readonly Regex RxAttribute = new(@"var\s+\w+\s*=\s*['""](data-[a-z0-9-]+)['""]\s*;", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RxKeyTerm = new(@"\(\(\s*i\s*\*\s*(\d+)\s*\+\s*(\d+)\s*\)\s*>>>\s*0\s*\)", RegexOptions.Compiled);
    private static readonly Regex RxMixTerm = new(@"\(\(\s*i\s*\*\s*(\d+)\s*\+\s*(\d+)\s*\)\s*&\s*0x[fF]{2}\s*\)", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, Regex> LinkRegexes = new();

    /// <summary>
    /// Varianti da provare per questa pagina: quella letta dallo script (se c'è), poi le conosciute.
    /// Solo quelle il cui attributo compare davvero nella pagina.
    /// </summary>
    public static List<LoonexLinkCipher> Candidates(string html)
    {
        var list = new List<LoonexLinkCipher>();
        if (FromScript(html) is { } found) list.Add(found);
        foreach (var k in Known) if (!list.Contains(k)) list.Add(k);
        return list.Where(c => html.Contains(c.Attribute + "=\"", StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>Variante descritta dallo script che decifra i link (null se lo script non c'è o non si riconosce).</summary>
    public static LoonexLinkCipher? FromScript(string html)
    {
        foreach (Match attr in RxAttribute.Matches(html))
        {
            // Lo script vero contiene subito dopo le due formule della chiave e del mescolamento
            var start = attr.Index;
            var end = html.IndexOf("</script>", start, StringComparison.OrdinalIgnoreCase);
            var script = end < 0 ? html[start..] : html[start..end];
            var key = RxKeyTerm.Match(script);
            var mix = RxMixTerm.Match(script);
            if (!key.Success || !mix.Success) continue;
            return new LoonexLinkCipher(attr.Groups[1].Value.ToLowerInvariant(),
                int.Parse(key.Groups[1].Value), int.Parse(key.Groups[2].Value),
                int.Parse(mix.Groups[1].Value), int.Parse(mix.Groups[2].Value));
        }
        return null;
    }

    /// <summary>Tag &lt;a&gt; con il link cifrato: gruppo 1 = valore dell'attributo.</summary>
    public Regex LinkRegex => LinkRegexes.GetOrAdd(Attribute, a =>
        new Regex($@"<a\b[^>]*\b{Regex.Escape(a)}=""([^""]+)""[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase));

    /// <summary>Link in chiaro, provando prima il seme della riga (data-s), poi tutti (come fa il sito).</summary>
    public string? Decode(string b64, int seed)
    {
        string? real = seed > 0 ? TryDecode(b64, seed) : null;
        for (int s = 1; real == null && s <= 128; s++) real = TryDecode(b64, s);
        return real;
    }

    public string? TryDecode(string b64, int seed)
    {
        byte[] bytes;
        try { bytes = Convert.FromBase64String(b64); } catch { return null; }

        var key = new byte[32];
        uint h = unchecked((uint)seed * FnvPrime);
        for (int i = 0; i < 32; i++)
        {
            h = unchecked((h ^ (uint)(i * KeyMul + KeyAdd)) * FnvPrime);
            key[i] = (byte)(h >> ((i % 4) * 8));
        }

        var sb = new StringBuilder(bytes.Length);
        for (int i = 0; i < bytes.Length; i++)
            sb.Append((char)(bytes[i] ^ key[i % 32] ^ ((i * MixMul + MixAdd) & 0xFF)));
        var u = sb.ToString();
        return IsValid(u) ? u : null;
    }

    /// <summary>Stesso controllo dello script del sito: percorso o URL, solo caratteri stampabili.</summary>
    public static bool IsValid(string u) =>
        u.Length >= 8 &&
        (u.StartsWith("/cartoni/") || u.StartsWith("/guarda/") || u.StartsWith("http://") || u.StartsWith("https://") || u.StartsWith('/')) &&
        u.All(c => c >= 0x21 && c <= 0x7E);

    /// <summary>Cifra un link (per i test: fa l'inverso di <see cref="TryDecode"/>).</summary>
    public string Encode(string link, int seed)
    {
        var key = new byte[32];
        uint h = unchecked((uint)seed * FnvPrime);
        for (int i = 0; i < 32; i++)
        {
            h = unchecked((h ^ (uint)(i * KeyMul + KeyAdd)) * FnvPrime);
            key[i] = (byte)(h >> ((i % 4) * 8));
        }
        var bytes = link.Select((c, i) => (byte)(c ^ key[i % 32] ^ ((i * MixMul + MixAdd) & 0xFF))).ToArray();
        return Convert.ToBase64String(bytes);
    }
}
