using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO.Compression;

namespace VerificaIntegrita;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args is ["--self-test"]) return SelfTest();
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }

    /// <summary>Builds two temp folders covering each status and checks the result. Exit code 0 = ok.</summary>
    static int SelfTest()
    {
        string root = Path.Combine(Path.GetTempPath(), "VerificaIntegrita-test-" + Guid.NewGuid().ToString("N"));
        string s = Path.Combine(root, "src"), d = Path.Combine(root, "dst");
        void W(string dir, string rel, string text)
        {
            var p = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
        }
        try
        {
            W(s, "uguale.txt", "x"); W(d, "uguale.txt", "x");
            W(s, "diverso.txt", "a"); W(d, "diverso.txt", "b");
            File.SetLastWriteTimeUtc(Path.Combine(d, "diverso.txt"), DateTime.UtcNow.AddHours(1)); // newer, modified on purpose
            W(s, "solo-origine.txt", "x");
            W(d, "solo-copia.txt", "x");
            W(s, @"sub\deep\annidato.txt", "y"); W(d, @"sub\deep\annidato.txt", "y");
            W(s, "Maiusc.TXT", "z"); W(d, "maiusc.txt", "z");
            W(s, "a;b.txt", "q"); W(d, "a;b.txt", "q");
            W(s, "bloccato.txt", "k"); W(d, "bloccato.txt", "k");
            File.SetAttributes(Path.Combine(s, "uguale.txt"), FileAttributes.Hidden);
            Directory.CreateDirectory(s + "2");
            W(s, @"dup\a.txt", "contenuto-dup"); W(s, @"dup\copia di a.txt", "contenuto-dup");
            File.SetLastWriteTimeUtc(Path.Combine(s, @"dup\a.txt"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(Path.Combine(s, @"dup\copia di a.txt"), new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            W(s, @"spostato\x.txt", "contenuto-spostato"); W(d, @"altrove\x.txt", "contenuto-spostato");

            // Silent corruption: same size and date, different content.
            var when = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            void Rot(string from, string to, int offset)
            {
                var bytes = File.ReadAllBytes(from);
                bytes[offset < 0 ? bytes.Length + offset : offset] ^= 1;
                File.WriteAllBytes(to, bytes);
                File.SetLastWriteTimeUtc(from, when);
                File.SetLastWriteTimeUtc(to, when);
            }
            W(s, "bitrot.txt", "abc");
            Rot(Path.Combine(s, "bitrot.txt"), Path.Combine(d, "bitrot.txt"), 0); // no internal checksum: undecidable
            using (var z = ZipFile.Open(Path.Combine(s, "archivio.zip"), ZipArchiveMode.Create))
            using (var e = z.CreateEntry("a.txt", CompressionLevel.NoCompression).Open())
                e.Write(new byte[1000]);
            Rot(Path.Combine(s, "archivio.zip"), Path.Combine(d, "archivio.zip"), 30 + 5 + 100); // Copia's ZIP data is corrupt
            using (var bmp = new Bitmap(8, 8)) bmp.Save(Path.Combine(d, "immagine.png"), ImageFormat.Png);
            Rot(Path.Combine(d, "immagine.png"), Path.Combine(s, "immagine.png"), -13); // Origine's PNG chunk CRC is corrupt
            string sevenZip = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe");
            bool has7z = File.Exists(sevenZip); // optional tool: covered only where installed
            if (has7z)
            {
                W(root, "dati.txt", new string('d', 500));
                Process.Start(sevenZip, ["a", "-mx0", "-bso0", "-bsp0", Path.Combine(s, "archivio.7z"), Path.Combine(root, "dati.txt")]).WaitForExit();
                Rot(Path.Combine(s, "archivio.7z"), Path.Combine(d, "archivio.7z"), 32 + 10); // Copia's 7z data is corrupt
            }

            List<Row> rows;
            using (new FileStream(Path.Combine(d, "bloccato.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
                rows = Integrity.CompareAsync(s, d, null, default).GetAwaiter().GetResult();

            var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["uguale.txt"] = Integrity.Integro,
                ["diverso.txt"] = Integrity.Diverso,
                ["solo-origine.txt"] = Integrity.Mancante,
                ["solo-copia.txt"] = Integrity.Extra,
                [@"sub\deep\annidato.txt"] = Integrity.Integro,
                ["maiusc.txt"] = Integrity.Integro,
                ["a;b.txt"] = Integrity.Integro,
                ["bloccato.txt"] = Integrity.NonLeggibile,
                ["bitrot.txt"] = Integrity.Danneggiato,
                ["archivio.zip"] = Integrity.Danneggiato,
                ["immagine.png"] = Integrity.Danneggiato,
                [@"dup\a.txt"] = Integrity.Mancante,
                [@"dup\copia di a.txt"] = Integrity.Mancante,
                [@"spostato\x.txt"] = Integrity.Mancante,
                [@"altrove\x.txt"] = Integrity.Extra,
            };
            if (has7z) expected["archivio.7z"] = Integrity.Danneggiato;
            var failures = new List<string>();
            if (rows.Count != expected.Count) failures.Add($"righe: {rows.Count}, attese {expected.Count}");
            foreach (var r in rows)
                if (expected.GetValueOrDefault(r.Percorso) != r.Stato) failures.Add($"{r.Percorso}: {r.Stato}");

            if (rows.Any(r => r.HashOrigine == null && r.Stato != Integrity.Extra && r.Stato != Integrity.NonLeggibile)
                || rows.Any(r => r.HashCopia == null && r.Stato != Integrity.Mancante && r.Stato != Integrity.NonLeggibile))
                failures.Add("hash mancante nel risultato");

            if (Integrity.CheckPaths(s, s) == null) failures.Add("CheckPaths: stessa cartella accettata");
            if (Integrity.CheckPaths(root, s) == null) failures.Add("CheckPaths: cartella annidata accettata");
            if (Integrity.CheckPaths(s, s + "2") != null) failures.Add("CheckPaths: prefisso comune rifiutato");
            if (Integrity.CheckPaths(s, d) != null) failures.Add("CheckPaths: cartelle valide rifiutate");
            if (Integrity.CheckPaths(s, d, Path.Combine(s, "out")) == null) failures.Add("CheckPaths: output dentro Origine accettato");
            if (Integrity.CheckPaths(s, d, root) == null) failures.Add("CheckPaths: output che contiene Copia accettato");
            if (Integrity.CheckPaths(s, d, "out") == null) failures.Add("CheckPaths: output relativo accettato");
            if (Integrity.CheckPaths(s, d, Path.Combine(root, "out")) != null) failures.Add("CheckPaths: output valido rifiutato");

            using (var running = new ManualResetEventSlim(false))
            {
                var paused = Task.Run(() => Integrity.CompareAsync(s, d, null, default, running));
                if (paused.Wait(500)) failures.Add("Pausa: il confronto è terminato mentre era in pausa");
                running.Set();
                if (!paused.Wait(5000)) failures.Add("Pausa: il confronto non è ripreso");
            }

            // Restore by copy: sources must stay untouched.
            string o = Path.Combine(root, "out");
            Restore.RunAsync(rows, s, d, o, false, null, null, default).GetAwaiter().GetResult();
            string Out(string rel) => File.Exists(Path.Combine(o, rel)) ? File.ReadAllText(Path.Combine(o, rel)) : "<assente>";
            string Hash(string path) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
            Row R(string rel) => rows.Single(r => string.Equals(r.Percorso, rel, StringComparison.OrdinalIgnoreCase));
            foreach (var r in rows.Where(r => r.Percorso != "bitrot.txt"))
                if (r.Ripristino?.StartsWith("Copiato") != true) failures.Add($"Ripristino {r.Percorso}: {r.Ripristino}");
            if (Out("diverso.txt") != "a" || Out("diverso_newer.txt") != "b") failures.Add("Ripristino: versioni di diverso.txt errate");
            if (Out(@"sub\deep\annidato.txt") != "y" || Out("solo-copia.txt") != "x" || Out("bloccato.txt") != "k") failures.Add("Ripristino: file mancanti nell'output");
            if (!R("bitrot.txt").Ripristino!.StartsWith(Restore.Left) || File.Exists(Path.Combine(o, "bitrot.txt"))) failures.Add("Ripristino: bitrot.txt non lasciato indietro");
            if (File.Exists(Path.Combine(o, "archivio.zip")) && Hash(Path.Combine(o, "archivio.zip")) != R("archivio.zip").HashOrigine) failures.Add("Ripristino: ZIP sbagliato");
            if (File.Exists(Path.Combine(o, "immagine.png")) && Hash(Path.Combine(o, "immagine.png")) != R("immagine.png").HashCopia) failures.Add("Ripristino: PNG sbagliato");
            if (!File.Exists(Path.Combine(s, "uguale.txt")) || !File.Exists(Path.Combine(d, "solo-copia.txt"))) failures.Add("Ripristino (copia): sorgenti modificate");

            // Second run into the same output: nothing may be overwritten.
            File.WriteAllText(Path.Combine(o, "solo-origine.txt"), "mio");
            Restore.RunAsync(rows, s, d, o, false, null, null, default).GetAwaiter().GetResult();
            if (Out("solo-origine.txt") != "mio" || R("solo-origine.txt").Ripristino?.Contains("esiste già") != true) failures.Add("Ripristino: file esistente sovrascritto");

            // Dedup: one copy per content, chosen by the rule; smaller files than the minimum are always copied.
            bool InOut(string dir, string rel) => File.Exists(Path.Combine(root, dir, rel));
            long saved = Restore.RunAsync(rows, s, d, Path.Combine(root, "out3"), false, new Dedup(DedupRule.PiuRecente, 0), null, default).GetAwaiter().GetResult();
            if (InOut("out3", @"dup\a.txt") || !InOut("out3", @"dup\copia di a.txt") || R(@"dup\a.txt").Ripristino?.StartsWith("Non copiato") != true)
                failures.Add("Deduplica (più recente): tenuto il file sbagliato");
            if (InOut("out3", @"spostato\x.txt") == InOut("out3", @"altrove\x.txt")) failures.Add("Deduplica: file spostato copiato due volte o mai");
            if (!InOut("out3", "diverso.txt") || !InOut("out3", "diverso_newer.txt")) failures.Add("Deduplica: versioni diverse perse");
            if (saved <= 0) failures.Add("Deduplica: spazio risparmiato non calcolato");
            Restore.RunAsync(rows, s, d, Path.Combine(root, "out4"), false, new Dedup(DedupRule.PiuVecchio, 0), null, default).GetAwaiter().GetResult();
            if (!InOut("out4", @"dup\a.txt") || InOut("out4", @"dup\copia di a.txt")) failures.Add("Deduplica (più vecchio): tenuto il file sbagliato");
            Restore.RunAsync(rows, s, d, Path.Combine(root, "out5"), false, new Dedup(DedupRule.PercorsoPiuCorto, 1 << 20), null, default).GetAwaiter().GetResult();
            if (!InOut("out5", @"dup\a.txt") || !InOut("out5", @"dup\copia di a.txt")) failures.Add("Deduplica: dimensione minima ignorata");
            Restore.RunAsync(rows, s, d, Path.Combine(root, "out6"), false, new Dedup(DedupRule.PercorsoPiuCorto, 0), null, default).GetAwaiter().GetResult();
            if (!InOut("out6", @"dup\a.txt") || InOut("out6", @"dup\copia di a.txt")) failures.Add("Deduplica (percorso più corto): tenuto il file sbagliato");

            W(Path.Combine(root, "out7"), @"dup\copia di a.txt", "occupato"); // the preferred file can't be written...
            Restore.RunAsync(rows, s, d, Path.Combine(root, "out7"), false, new Dedup(DedupRule.PiuRecente, 0), null, default).GetAwaiter().GetResult();
            if (!InOut("out7", @"dup\a.txt")) failures.Add("Deduplica: nessun ripiego quando il file preferito fallisce"); // ...so the next one is

            // Restore by move: identical files leave their Copia twin; unrecoverable files stay in both.
            string o2 = Path.Combine(root, "out2");
            var rows2 = Integrity.CompareAsync(s, d, null, default).GetAwaiter().GetResult();
            Restore.RunAsync(rows2, s, d, o2, true, null, null, default).GetAwaiter().GetResult();
            if (File.Exists(Path.Combine(s, "uguale.txt")) || !File.Exists(Path.Combine(d, "uguale.txt")) || !File.Exists(Path.Combine(o2, "uguale.txt")))
                failures.Add("Sposta: uguale.txt non spostato correttamente");
            if (File.Exists(Path.Combine(d, "solo-copia.txt")) || File.Exists(Path.Combine(s, "archivio.zip")) || !File.Exists(Path.Combine(d, "archivio.zip")))
                failures.Add("Sposta: file sbagliati rimossi");
            if (!File.Exists(Path.Combine(s, "bitrot.txt")) || !File.Exists(Path.Combine(d, "bitrot.txt"))) failures.Add("Sposta: file irrecuperabile rimosso");

            // Export types, on the rows of the last dedup restore (out7): each picks exactly its rows.
            int Count(string type) => rows.Count(Integrity.ExportTypes.Single(t => t.Name == type).Match);
            if (Count("Completo") != rows.Count || Count("Diverso") != 1 || Count("Integro") != 4 || Count("Mancante") != 4
                || Count("Tutti tranne gli integri") != rows.Count - 4 || Count("Ripristino: duplicati non copiati") == 0
                || Count("Ripristino: lasciati indietro") != 1)
                failures.Add("Export: filtri per tipo errati " + string.Join(", ", Integrity.ExportTypes.Select(t => $"{t.Name}={Count(t.Name)}")));

            var csv = Path.Combine(root, "out.csv");
            Integrity.WriteCsv(csv, rows);
            if (File.ReadAllLines(csv).Length != rows.Count + 1) failures.Add("CSV: numero di righe errato");

            foreach (var f in failures) Console.Error.WriteLine("FAIL " + f);
            Console.Error.WriteLine(failures.Count == 0 ? "OK" : $"{failures.Count} errori");
            return failures.Count == 0 ? 0 : 1;
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
