using DownloadManager.Services.Conversion;
using Xunit;

namespace DownloadManager.Tests;

public class OutputNamingTests
{
    private static PlannedOutput Mp4(string suffix = ".web", bool always = false) =>
        new(suffix, ".mp4", "mp4", Array.Empty<FfmpegAttempt>(), true, always);

    private static Func<string, bool> Existing(params string[] files)
    {
        var set = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        return set.Contains;
    }

    [Fact]
    public void Keep_MkvToMp4_UsesPlainNameWhenFree()
    {
        var t = OutputNaming.Resolve(@"C:\Video\Film.mkv", Mp4(), false, Existing(@"C:\Video\Film.mkv"));
        Assert.Equal(@"C:\Video\Film.mp4", t.Path);
        Assert.False(t.ReplacesInPlace);
        Assert.False(t.DeleteSource);
    }

    [Fact]
    public void Keep_Mp4ToMp4_AddsSuffix_ThenNumber()
    {
        var t = OutputNaming.Resolve(@"C:\Video\Film.mp4", Mp4(), false, Existing(@"C:\Video\Film.mp4"));
        Assert.Equal(@"C:\Video\Film.web.mp4", t.Path);

        var t2 = OutputNaming.Resolve(@"C:\Video\Film.mp4", Mp4(), false, Existing(@"C:\Video\Film.mp4", @"C:\Video\Film.web.mp4"));
        Assert.Equal(@"C:\Video\Film.web (2).mp4", t2.Path);
    }

    [Fact]
    public void Keep_NeverOverwritesExistingMp4()
    {
        var t = OutputNaming.Resolve(@"C:\Video\Film.mkv", Mp4(), false, Existing(@"C:\Video\Film.mkv", @"C:\Video\Film.mp4"));
        Assert.Equal(@"C:\Video\Film.web.mp4", t.Path);
    }

    [Fact]
    public void Replace_SameExtension_ReplacesInPlace()
    {
        var t = OutputNaming.Resolve(@"C:\Video\Film.mp4", Mp4(), true, Existing(@"C:\Video\Film.mp4"));
        Assert.Equal(@"C:\Video\Film.mp4", t.Path);
        Assert.True(t.ReplacesInPlace);
        Assert.False(t.DeleteSource);
    }

    [Fact]
    public void Replace_MkvToMp4_DeletesSourceAfter()
    {
        var t = OutputNaming.Resolve(@"C:\Video\Film.mkv", Mp4(), true, Existing(@"C:\Video\Film.mkv"));
        Assert.Equal(@"C:\Video\Film.mp4", t.Path);
        Assert.True(t.DeleteSource);
    }

    [Fact]
    public void Replace_MkvToMp4_WhenMp4Exists_KeepsBothAndExplains()
    {
        var t = OutputNaming.Resolve(@"C:\Video\Film.mkv", Mp4(), true, Existing(@"C:\Video\Film.mkv", @"C:\Video\Film.mp4"));
        Assert.Equal(@"C:\Video\Film.web.mp4", t.Path);
        Assert.False(t.DeleteSource);
        Assert.False(t.ReplacesInPlace);
        Assert.NotNull(t.Note);
    }

    [Fact]
    public void AlwaysSuffix_IgnoresReplace()
    {
        var t = OutputNaming.Resolve(@"C:\Video\Film.mp4", Mp4(".720p", always: true), true, Existing(@"C:\Video\Film.mp4"));
        Assert.Equal(@"C:\Video\Film.720p.mp4", t.Path);
        Assert.False(t.ReplacesInPlace);
        Assert.False(t.DeleteSource);
    }

    [Fact]
    public void RemotePaths_KeepForwardSlashes_AndAreCaseSensitive()
    {
        var t = OutputNaming.Resolve("/media/Serie/Ep 01.mkv", Mp4(), true, Existing("/media/Serie/Ep 01.mkv"));
        Assert.Equal("/media/Serie/Ep 01.mp4", t.Path);
        Assert.True(t.DeleteSource);

        // Su Linux "Ep 01.MP4" è un altro file: non è una sostituzione sul posto
        var t2 = OutputNaming.Resolve("/media/Ep.MP4", Mp4(), true, _ => false);
        Assert.Equal("/media/Ep.mp4", t2.Path);
        Assert.False(t2.ReplacesInPlace);
    }

    [Fact]
    public void Srt_UsesTrackSuffix()
    {
        var srt = new PlannedOutput(".ita.forced", ".srt", "srt", Array.Empty<FfmpegAttempt>(), false, AlwaysSuffix: true);
        var t = OutputNaming.Resolve("/m/Film.mkv", srt, false, _ => false);
        Assert.Equal("/m/Film.ita.forced.srt", t.Path);
    }
}

public class OutputNamingRootTests
{
    [Fact]
    public void FileInServerRoot_KeepsLeadingSlash()
    {
        var mp4 = new PlannedOutput(".web", ".mp4", "mp4", Array.Empty<FfmpegAttempt>(), true);
        Assert.Equal("/Film.mp4", OutputNaming.Resolve("/Film.mkv", mp4, false, _ => false).Path);
        var same = OutputNaming.Resolve("/Film.mp4", mp4, true, _ => true);
        Assert.Equal("/Film.mp4", same.Path);
        Assert.True(same.ReplacesInPlace);
        Assert.Equal("Film.web.mp4", OutputNaming.Resolve("Film.mp4", mp4, false, p => p == "Film.mp4").Path);
        // Tutti i nomi occupati: errore, mai sovrascrivere
        Assert.Throws<ConvertException>(() => OutputNaming.Resolve("/Film.mp4", mp4, false, _ => true));
    }
}
