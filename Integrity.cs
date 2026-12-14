using System.Security.Cryptography;
using System.Text;

namespace VerificaIntegrita;

public record Row(string Percorso, string Stato, string? HashOrigine, string? HashCopia, string? Errore, string? Ripristino = null);

public static class Integrity
{
    public const string Integro = "Integro", Diverso = "Diverso", Mancante = "Mancante", Extra = "Extra",
        Danneggiato = "Danneggiato", NonLeggibile = "Non leggibile";

    public static readonly string[] Stati = [Integro, Diverso, Mancante, Extra, Danneggiato, NonLeggibile];

    /// <summary>Which rows each CSV export type contains.</summary>
    public static readonly (string Name, Func<Row, bool> Match)[] ExportTypes =
    [
        ("Completo", _ => true),
        ("Tutti tranne gli integri", r => r.Stato != Integro),
        .. Stati.Select(st => (st, (Func<Row, bool>)(r => r.Stato == st))),
        ("Con errori", r => r.Errore != null || r.Ripristino?.Contains("Errore") == true),
        ("Ripristino: lasciati indietro", r => r.Ripristino?.StartsWith(Restore.Left) == true),
        ("Ripristino: duplicati non copiati", r => r.Ripristino?.StartsWith("Non copiato") == true),
    ];

    // Default options would skip Hidden/System files and silently ignore inaccessible folders.
    static readonly EnumerationOptions AllEntries = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    /// <param name="outDir">Restore folder; "" = no restore. It may not exist yet.</param>
    public static string? CheckPaths(string src, string dst, string outDir = "")
    {
        if (!Directory.Exists(src)) return "La cartella Origine non esiste.";
        if (!Directory.Exists(dst)) return "La cartella Copia non esiste.";
        string a = WithSeparator(Path.GetFullPath(src)), b = WithSeparator(Path.GetFullPath(dst));
        if (Overlap(a, b)) return "Le cartelle coincidono o una è contenuta nell'altra.";
        if (outDir == "") return null;
        if (!Path.IsPathFullyQualified(outDir)) return "Indica un percorso completo per la cartella di output.";
        string o = WithSeparator(Path.GetFullPath(outDir));
        if (Overlap(o, a) || Overlap(o, b)) return "La cartella di output deve essere separata da Origine e Copia (né uguale, né dentro, né contenitore).";
        return null;
    }

    static bool Overlap(string a, string b) =>
        a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);

    // Silent corruption (bit rot) keeps size and date; FAT/exFAT store times at 2 s resolution.
    static bool SameMeta(FileInfo a, FileInfo b) =>
        a.Length == b.Length && Math.Abs((a.LastWriteTimeUtc - b.LastWriteTimeUtc).TotalSeconds) <= 2;

    static string WithSeparator(string p) => Path.EndsInDirectorySeparator(p) ? p : p + Path.DirectorySeparatorChar;

    /// <summary>Files (relative path → info) and unreadable folders (relative path → error).</summary>
    static (Dictionary<string, FileInfo> Files, Dictionary<string, string> BadDirs) Scan(string root, ManualResetEventSlim? running, CancellationToken ct)
    {
        var files = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        var badDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<DirectoryInfo>([new DirectoryInfo(root)]);
        while (stack.Count > 0)
        {
            running?.Wait(ct);
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            try
            {
                foreach (var e in dir.EnumerateFileSystemInfos("*", AllEntries))
                {
                    if (e is FileInfo f) files[Path.GetRelativePath(root, f.FullName)] = f;
                    // Junctions/symlinked folders are not followed: they may loop or leave the root.
                    else if (!e.Attributes.HasFlag(FileAttributes.ReparsePoint)) stack.Push((DirectoryInfo)e);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                badDirs[WithSeparator(Path.GetRelativePath(root, dir.FullName))] = ex.Message;
            }
        }
        return (files, badDirs);
    }

    internal static async Task<(string? Hash, string? Stato, string? Errore)> HashAsync(string path, CancellationToken ct)
    {
        FileStream fs;
        try
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, NonLeggibile, ex.Message);
        }
        await using (fs)
        {
            try { return (Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct)), null, null); }
            catch (IOException ex) { return (null, Danneggiato, ex.Message); } // opened fine, failed mid-read: bad sector/CRC
        }
    }

    /// <param name="running">When reset, the comparison pauses before the next folder/file (a file being hashed is finished first).</param>
    public static async Task<List<Row>> CompareAsync(string src, string dst, IProgress<(string Fase, int Done, int Total)>? progress,
        CancellationToken ct, ManualResetEventSlim? running = null)
    {
        var (a, badA) = Scan(src, running, ct);
        var (b, badB) = Scan(dst, running, ct);
        var rows = new List<Row>();
        foreach (var (p, e) in badA) rows.Add(new(p, NonLeggibile, null, null, "Origine: " + e));
        foreach (var (p, e) in badB) rows.Add(new(p, NonLeggibile, null, null, "Copia: " + e));
        var all = a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var noFile = Task.FromResult<(string?, string?, string?)>((null, null, null));
        long lastReport = 0;
        for (int i = 0; i < all.Count; i++)
        {
            running?.Wait(ct); // runs on a pool thread, so blocking here doesn't freeze the UI
            var p = all[i];
            if (Environment.TickCount64 - lastReport > 100) { progress?.Report(("Calcolo hash", i, all.Count)); lastReport = Environment.TickCount64; }
            // Both sides at once: source and copy are usually on different disks.
            var ta = a.TryGetValue(p, out var fa) ? HashAsync(fa.FullName, ct) : noFile;
            var tb = b.TryGetValue(p, out var fb) ? HashAsync(fb.FullName, ct) : noFile;
            await Task.WhenAll(ta, tb);
            var (ha, sa, ea) = ta.Result;
            var (hb, sb, eb) = tb.Result;
            string stato = fb is null ? Mancante : fa is null ? Extra
                : sa ?? sb ?? (ha == hb ? Integro : SameMeta(fa, fb) ? Danneggiato : Diverso);
            string? err = (ea, eb) switch
            {
                (null, null) when stato == Danneggiato => "Stessa dimensione e data ma contenuto diverso: corruzione silenziosa",
                (null, null) => null,
                (_, null) => "Origine: " + ea,
                (null, _) => "Copia: " + eb,
                _ => $"Origine: {ea} | Copia: {eb}",
            };
            rows.Add(new(p, stato, ha, hb, err));
        }
        progress?.Report(("Calcolo hash", all.Count, all.Count));
        rows.Sort((x, y) => StringComparer.OrdinalIgnoreCase.Compare(x.Percorso, y.Percorso));
        return rows;
    }

    public static void WriteCsv(string file, IEnumerable<Row> rows)
    {
        static string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
        // ';' + UTF-8 BOM: opens correctly in Excel with Italian locale.
        var sb = new StringBuilder("Percorso;Stato;SHA-256 Origine;SHA-256 Copia;Errore;Ripristino\r\n");
        foreach (var r in rows)
            sb.Append(string.Join(';', Q(r.Percorso), Q(r.Stato), Q(r.HashOrigine), Q(r.HashCopia), Q(r.Errore), Q(r.Ripristino))).Append("\r\n");
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
    }
}
