using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;

namespace VerificaIntegrita;

public enum DedupRule { PiuRecente, PiuVecchio, PercorsoPiuCorto }

/// <param name="MinBytes">Smaller files are always copied.</param>
public record Dedup(DedupRule Rule, long MinBytes);

/// <summary>Rebuilds a healthy set of files in a third folder; never writes into Origine or Copia.</summary>
public static class Restore
{
    public const string Left = "Lasciato indietro";

    static readonly string SevenZip = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe");
    static readonly byte[] PngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], SevenZipSig = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];

    /// <summary>One file to write into the output.</summary>
    record Item(int Row, string From, string Hash, string Side, string Rel, long Size, DateTime Time, string Note = "");

    /// <returns>Bytes not copied because they duplicate content already written.</returns>
    public static async Task<long> RunAsync(List<Row> rows, string src, string dst, string outDir, bool move, Dedup? dedup,
        IProgress<(string Fase, int Done, int Total)>? progress, CancellationToken ct, ManualResetEventSlim? running = null)
    {
        var parts = rows.Select(_ => new List<string>()).ToArray();
        void Record(int row, string text)
        {
            parts[row].Add(text);
            rows[row] = rows[row] with { Ripristino = string.Join(" | ", parts[row]) }; // updated as it goes: a cancel still shows what was done
        }

        // 1. Plan: decide what to write (reads only: dates, sizes, format checks).
        var items = new List<Item>();
        long lastReport = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            running?.Wait(ct);
            if (Environment.TickCount64 - lastReport > 100) { progress?.Report(("Preparazione ripristino", i, rows.Count)); lastReport = Environment.TickCount64; }
            try
            {
                var (left, planned) = await Plan(rows[i], i, src, dst, ct);
                if (left != null) Record(i, left);
                items.AddRange(planned);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Record(i, "Errore: " + ex.Message); }
        }

        // 2. Within each group of identical files, the one preferred by the rule is written first; the others are skipped.
        long minBytes = Math.Max(1, dedup?.MinBytes ?? 0); // empty files are never "duplicates"
        bool Dedupable(Item it) => dedup != null && it.Size >= minBytes;
        var rank = new int[items.Count];
        if (dedup != null)
            foreach (var g in items.Select((it, k) => (it, k)).Where(x => Dedupable(x.it)).GroupBy(x => x.it.Hash))
            {
                var ordered = dedup.Rule switch
                {
                    DedupRule.PiuRecente => g.OrderByDescending(x => x.it.Time),
                    DedupRule.PiuVecchio => g.OrderBy(x => x.it.Time),
                    _ => g.OrderBy(x => x.it.Rel.Length),
                };
                int r = 0;
                foreach (var x in ordered.ThenBy(x => x.it.Rel, StringComparer.OrdinalIgnoreCase)) rank[x.k] = r++;
            }

        var written = new Dictionary<string, string>(); // hash → output path already written
        long saved = 0;
        var order = Enumerable.Range(0, items.Count).OrderBy(k => rank[k]).ThenBy(k => k).ToList();
        for (int n = 0; n < order.Count; n++)
        {
            running?.Wait(ct);
            if (Environment.TickCount64 - lastReport > 100) { progress?.Report(("Ripristino", n, order.Count)); lastReport = Environment.TickCount64; }
            var it = items[order[n]];
            if (Dedupable(it) && written.TryGetValue(it.Hash, out var keptRel))
            {
                Record(it.Row, $"Non copiato: duplicato di {keptRel}");
                saved += it.Size;
                continue;
            }
            // If the preferred file fails, the next one of its group is tried and takes its place.
            string res = await Put(it, outDir, move, ct);
            if (!res.StartsWith("Errore")) written.TryAdd(it.Hash, it.Rel);
            Record(it.Row, res + it.Note);
        }
        progress?.Report(("Ripristino", order.Count, order.Count));
        return saved;
    }

    static async Task<(string? Left, List<Item> Items)> Plan(Row r, int row, string src, string dst, CancellationToken ct)
    {
        if (Path.EndsInDirectorySeparator(r.Percorso)) return (Left + ": cartella non leggibile", []);
        string pa = Path.Combine(src, r.Percorso), pb = Path.Combine(dst, r.Percorso);
        string? ha = r.HashOrigine, hb = r.HashCopia;
        Item It(string from, string hash, string side, string? rel = null, string note = "")
        {
            var fi = new FileInfo(from);
            return new(row, from, hash, side, rel ?? r.Percorso, fi.Length, fi.LastWriteTimeUtc, note);
        }

        switch (r.Stato)
        {
            case Integrity.Integro:
            case Integrity.Mancante:
                return ha == null ? (Left + ": non leggibile", []) : (null, [It(pa, ha, "Origine")]);
            case Integrity.Extra:
                return hb == null ? (Left + ": non leggibile", []) : (null, [It(pb, hb, "Copia")]);
            case Integrity.Diverso:
            {
                Item a = It(pa, ha!, "Origine"), b = It(pb, hb!, "Copia");
                string newerRel = Path.Combine(Path.GetDirectoryName(r.Percorso)!,
                    Path.GetFileNameWithoutExtension(r.Percorso) + "_newer" + Path.GetExtension(r.Percorso));
                // Same time but different size counts the Copia as newer.
                return (null, b.Time >= a.Time ? [a, b with { Rel = newerRel }] : [a with { Rel = newerRel }, b]);
            }
            default: // Danneggiato, Non leggibile
                if (ha == null && hb == null) return (Left + ": illeggibile in entrambe", []);
                if (hb == null) return (null, [It(pa, ha!, "Origine")]);
                if (ha == null) return (null, [It(pb, hb, "Copia")]);
                // Both readable but different (silent corruption): let the format's own checksums pick the good one.
                return (await CheckFormat(pa, ct), await CheckFormat(pb, ct)) switch
                {
                    (true, false) => (null, [It(pa, ha, "Origine", note: " (la Copia non supera la verifica del formato)")]),
                    (false, true) => (null, [It(pb, hb, "Copia", note: " (l'Origine non supera la verifica del formato)")]),
                    (true, true) => (Left + ": entrambe superano la verifica del formato", []),
                    (false, false) => (Left + ": entrambe non superano la verifica del formato", []),
                    _ => (Left + ": formato senza controllo interno, impossibile stabilire la versione buona", []),
                };
        }
    }

    /// <summary>Copies, verifies the copy against the hash from the analysis, and only then removes the source (move).</summary>
    static async Task<string> Put(Item it, string outDir, bool move, CancellationToken ct)
    {
        string target = Path.Combine(outDir, it.Rel);
        if (File.Exists(target)) return $"Errore: {it.Rel} esiste già nella cartella di output";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(it.From, target);
            var (h, _, e) = await Integrity.HashAsync(target, ct);
            if (h != it.Hash)
            {
                File.Delete(target);
                return $"Errore: la copia da {it.Side} non corrisponde all'hash ({e ?? "il file è cambiato dopo l'analisi"})";
            }
        }
        catch (OperationCanceledException) { File.Delete(target); throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(target); } catch (IOException) { }
            return "Errore: " + ex.Message;
        }
        if (!move) return "Copiato da " + it.Side;
        try { File.Delete(it.From); return "Spostato da " + it.Side; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"Copiato da {it.Side} (non rimosso: {ex.Message})"; }
    }

    /// <returns>true/false when the format has its own checksums (PNG, ZIP/Office, 7z/RAR via 7-Zip), null when it can't be checked.</returns>
    internal static async Task<bool?> CheckFormat(string path, CancellationToken ct)
    {
        try
        {
            var head = new byte[8];
            using (var fs = File.OpenRead(path))
            {
                fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
                if (head.AsSpan().SequenceEqual(PngSig)) return CheckPng(fs);
            }
            if (head.AsSpan().StartsWith("PK\x03\x04"u8)) // ZIP, DOCX, XLSX, ODT...: .NET verifies each entry's CRC32 on read
            {
                using var zip = ZipFile.OpenRead(path);
                foreach (var e in zip.Entries)
                {
                    await using var s = e.Open();
                    await s.CopyToAsync(Stream.Null, ct);
                }
                return true;
            }
            if (head.AsSpan().StartsWith(SevenZipSig) || head.AsSpan().StartsWith("Rar!\x1A\x07"u8)) return await Test7z(path, ct);
            return null;
        }
        catch (NotSupportedException) { return null; } // e.g. encrypted ZIP entries
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return false; }
    }

    static async Task<bool?> Test7z(string path, CancellationToken ct)
    {
        if (!File.Exists(SevenZip)) return null;
        var psi = new ProcessStartInfo(SevenZip) { CreateNoWindow = true, UseShellExecute = false };
        // -pX: dummy password, so an encrypted archive fails instead of waiting for a prompt.
        foreach (var a in new[] { "t", "-y", "-pX", "-bso0", "-bse0", "-bsp0", "--", path }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { p.Kill(); throw; }
        return p.ExitCode == 0;
    }

    /// <summary>Checks every chunk's CRC32; the stream is positioned right after the signature.</summary>
    static bool CheckPng(Stream s)
    {
        var len4 = new byte[4];
        while (s.ReadAtLeast(len4, 4, throwOnEndOfStream: false) == 4)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(len4);
            if (len < 0 || len > s.Length - s.Position - 8) return false;
            var chunk = new byte[len + 8]; // type + data + crc
            s.ReadExactly(chunk);
            if (Crc32(chunk.AsSpan(0, len + 4)) != BinaryPrimitives.ReadUInt32BigEndian(chunk.AsSpan(len + 4))) return false;
            if (chunk.AsSpan(0, 4).SequenceEqual("IEND"u8)) return true;
        }
        return false; // truncated before IEND
    }

    static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            c ^= b;
            for (int k = 0; k < 8; k++) c = (c >> 1) ^ (0xEDB88320 & (0u - (c & 1)));
        }
        return ~c;
    }
}
