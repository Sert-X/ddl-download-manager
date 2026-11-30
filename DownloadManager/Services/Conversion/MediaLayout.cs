using System.Buffers.Binary;
using System.Text;

namespace DownloadManager.Services.Conversion;

/// <summary>Formato reale del file (letto dai byte, non dall'estensione).</summary>
public enum MediaContainer { Other = 0, Mp4 = 1, Matroska = 2 }

/// <param name="FastStart">MP4 con l'indice ("moov") prima dei dati: il browser può iniziare a riprodurre subito.</param>
public sealed record MediaLayout(MediaContainer Container, bool FastStart)
{
    public static readonly MediaLayout Unknown = new(MediaContainer.Other, false);

    private static readonly HashSet<string> Mp4TopBoxes = new(StringComparer.Ordinal)
        { "ftyp", "moov", "mdat", "free", "skip", "wide", "pnot", "uuid", "styp", "meta", "pdin", "moof", "mfra", "sidx" };

    /// <summary>
    /// Legge le intestazioni dei box di primo livello (pochi byte, con seek): funziona anche su uno
    /// stream SFTP senza scaricare il file. Lo stream deve permettere il seek.
    /// </summary>
    public static async Task<MediaLayout> InspectAsync(Stream s, CancellationToken ct = default)
    {
        var head = new byte[16];
        s.Position = 0;
        int got = await ReadFullAsync(s, head, 0, 8, ct);
        if (got < 8) return Unknown;

        // EBML (Matroska / WebM)
        if (head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3)
            return new MediaLayout(MediaContainer.Matroska, false);

        var firstType = Encoding.ASCII.GetString(head, 4, 4);
        if (!Mp4TopBoxes.Contains(firstType)) return Unknown;

        long length = s.Length;
        long pos = 0;
        bool sawMoov = false;
        for (int i = 0; i < 10_000 && pos + 8 <= length; i++)
        {
            s.Position = pos;
            if (await ReadFullAsync(s, head, 0, 8, ct) < 8) break;
            long size = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(0, 4));
            var type = Encoding.ASCII.GetString(head, 4, 4);
            int header = 8;
            if (size == 1)
            {
                if (await ReadFullAsync(s, head, 8, 8, ct) < 8) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(8, 8));
                header = 16;
            }
            else if (size == 0) size = length - pos;   // box fino alla fine del file

            if (type == "moov") sawMoov = true;
            if (type == "mdat") return new MediaLayout(MediaContainer.Mp4, sawMoov);
            if (size < header) break;                  // box non valido: ci si ferma
            pos += size;
        }
        return new MediaLayout(MediaContainer.Mp4, sawMoov);
    }

    public static async Task<MediaLayout> InspectFileAsync(string path, CancellationToken ct = default)
    {
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return await InspectAsync(fs, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch { return Unknown; }
    }

    private static async Task<int> ReadFullAsync(Stream s, byte[] buf, int offset, int count, CancellationToken ct)
    {
        int total = 0;
        while (total < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(offset + total, count - total), ct);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
