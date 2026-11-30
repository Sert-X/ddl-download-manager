using DownloadManager.Services.Streaming.Loonex;
using Xunit;

namespace DownloadManager.Tests;

/// <summary>Link cifrati degli episodi di Loonex (il sito cambia ogni tanto nome dell'attributo e costanti).</summary>
public class LoonexLinkCipherTests
{
    private static LoonexLinkCipher Play => LoonexLinkCipher.Known.Single(k => k.Attribute == "data-lx-play");
    private static LoonexLinkCipher Watch => LoonexLinkCipher.Known.Single(k => k.Attribute == "data-lx-watch");

    /// <summary>Script del sito a novembre 2026 (parti che contano), con data-lx-play e 19/53.</summary>
    private const string Script2026 = """
        <script>
        (function() {
            var _a = 'data-lx-play';
            var _seed = 36;
            function _rk(seed) {
                var h = Math.imul(seed, 0x01000193) >>> 0;
                var k = [];
                for (var i = 0; i < 32; i++) {
                    h = Math.imul(h ^ ((i * 109 + 89) >>> 0), 0x01000193) >>> 0;
                    k.push((h >>> ((i % 4) * 8)) & 0xFF);
                }
                return k;
            }
            function _rdec(b64, seed) {
                for (var i = 0; i < bin.length; i++) {
                    out += String.fromCharCode(bin.charCodeAt(i) ^ k[i % k.length] ^ ((i * 19 + 53) & 0xFF));
                }
            }
        })();
        </script>
        """;

    /// <summary>Link vero preso dalla pagina di Ben 10 (data-lx-play, data-s="36").</summary>
    private const string RealEncoded = "8ox5tz0cbXHez2KEE9gP6N8KQLrscEtZK5uEeKePXMUUaIUXES+GwzBlw7smX7NdOrAc3k7V";

    [Fact]
    public void RealLinkFromTheSite_Decodes()
    {
        var cipher = Play;
        Assert.Equal("https://loonex.eu/cartoni/guarda.php?id=ben10_2005_ep1", cipher.Decode(RealEncoded, 36));
        // Seme sbagliato o assente: si provano tutti, come fa il sito
        Assert.Equal("https://loonex.eu/cartoni/guarda.php?id=ben10_2005_ep1", cipher.Decode(RealEncoded, 0));
        // Con le costanti vecchie lo stesso link non si decodifica (era il guasto)
        Assert.Null(Watch.Decode(RealEncoded, 36));
    }

    [Fact]
    public void Script_IsReadFromThePage()
    {
        var c = LoonexLinkCipher.FromScript("<html>" + Script2026 + "</html>");
        Assert.Equal(new LoonexLinkCipher("data-lx-play", 109, 89, 19, 53), c);
    }

    [Fact]
    public void FutureVariant_IsReadFromScript_WithoutAppUpdate()
    {
        var script = Script2026.Replace("data-lx-play", "data-lx-go").Replace("(i * 19 + 53)", "(i * 23 + 71)");
        var cipher = LoonexLinkCipher.FromScript(script)!;
        Assert.Equal(new LoonexLinkCipher("data-lx-go", 109, 89, 23, 71), cipher);

        var link = "/cartoni/guarda.php?id=serie_ep7";
        var html = script + $"""<a href="https://loonex.eu/guarda/start1.mp4" data-v="ZXNjYQ==" data-lx-go="{cipher.Encode(link, 12)}" data-s="12">""";
        var candidates = LoonexLinkCipher.Candidates(html);
        Assert.Equal(cipher, candidates[0]);
        var m = candidates[0].LinkRegex.Match(html);
        Assert.True(m.Success);
        Assert.Equal(link, candidates[0].Decode(m.Groups[1].Value, 12));
    }

    [Fact]
    public void Candidates_OnlyAttributesPresent_ScriptFirstThenKnown()
    {
        var oldPage = $"""<a data-lx-watch="{Watch.Encode("/cartoni/guarda.php?id=a_1x01", 5)}" data-s="5">""";
        Assert.Equal(new[] { Watch }, LoonexLinkCipher.Candidates(oldPage));   // la pagina vecchia funziona ancora

        var newPage = Script2026 + """<a data-lx-play="abc" data-s="1">""";
        Assert.Equal(new[] { Play }, LoonexLinkCipher.Candidates(newPage));
        Assert.Empty(LoonexLinkCipher.Candidates("<html>nessun episodio</html>"));
    }

    [Fact]
    public void Decoy_DataV_IsNeverUsed()
    {
        var html = Script2026 + $"""<a href="x" data-v="{RealEncoded}" data-s="36">""";
        Assert.False(Play.LinkRegex.IsMatch(html));
    }

    [Theory]
    [InlineData("/cartoni/guarda.php?id=x", true)]
    [InlineData("https://loonex.eu/x", true)]
    [InlineData("abc", false)]
    [InlineData("/a b c d e f", false)]
    public void IsValid(string u, bool ok) => Assert.Equal(ok, LoonexLinkCipher.IsValid(u));
}
