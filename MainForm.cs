namespace VerificaIntegrita;

sealed class MainForm : Form
{
    readonly TextBox src = new() { Dock = DockStyle.Fill }, dst = new() { Dock = DockStyle.Fill },
        outDir = new() { Dock = DockStyle.Fill, PlaceholderText = "facoltativa: se indicata, vi ricostruisce i file recuperabili" };
    readonly Button browseSrc = new() { Text = "Sfoglia...", AutoSize = true },
        browseDst = new() { Text = "Sfoglia...", AutoSize = true },
        browseOut = new() { Text = "Sfoglia...", AutoSize = true },
        start = new() { Text = "Avvia verifica", AutoSize = true },
        pause = new() { Text = "Pausa", AutoSize = true, Enabled = false },
        cancel = new() { Text = "Annulla", AutoSize = true, Enabled = false },
        export = new() { Text = "Esporta CSV...", AutoSize = true, Enabled = false };
    readonly CheckBox move = new() { Text = "Sposta i file nell'output invece di copiarli (i file identici restano nella Copia)", AutoSize = true };
    readonly CheckBox dedup = new() { Text = "Non copiare i duplicati; di file identici tieni:", AutoSize = true, Anchor = AnchorStyles.Left };
    readonly ComboBox dedupRule = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    readonly NumericUpDown dedupMinMb = new() { Maximum = 1_000_000, Width = 80 };
    readonly FlowLayoutPanel dedupPanel = new() { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
    long savedBytes;
    readonly ComboBox exportType = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220, Enabled = false };
    readonly ProgressBar bar = new() { Dock = DockStyle.Fill, Maximum = 1000 };
    readonly Label summary = new() { AutoSize = true, Dock = DockStyle.Fill, Text = "Scegli le due cartelle e premi Avvia." };
    readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
    };
    List<Row> rows = [];
    CancellationTokenSource? cts;
    readonly ManualResetEventSlim running = new(true);
    DataGridViewColumn? sortColumn;
    bool sortDescending;

    public MainForm()
    {
        Text = "Verifica integrità cartelle (SHA-256)";
        Size = new Size(1100, 700);
        MinimumSize = new Size(700, 400);

        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(8) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        AddRow(t, 0, "Origine:", src, browseSrc);
        AddRow(t, 1, "Copia:", dst, browseDst);
        AddRow(t, 2, "Output:", outDir, browseOut);
        t.Controls.Add(move, 1, 3);
        // Order matches DedupRule.
        dedupRule.Items.AddRange(["il più recente", "il più vecchio", "il percorso più corto"]);
        dedupRule.SelectedIndex = (int)DedupRule.PiuRecente;
        dedupPanel.Controls.AddRange([dedup, dedupRule,
            new Label { Text = "solo file da almeno (MB):", AutoSize = true, Anchor = AnchorStyles.Left }, dedupMinMb]);
        t.Controls.Add(dedupPanel, 1, 4);
        t.SetColumnSpan(dedupPanel, 2);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        exportType.Items.AddRange(Integrity.ExportTypes.Select(t => (object)t.Name).ToArray());
        exportType.SelectedIndex = 0;
        buttons.Controls.AddRange([start, pause, cancel, export, exportType]);
        Control[] spanning = [buttons, bar, summary, grid];
        for (int i = 0; i < spanning.Length; i++)
        {
            t.Controls.Add(spanning[i], 0, i + 5);
            t.SetColumnSpan(spanning[i], 3);
        }
        for (int i = 0; i < 8; i++) t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(t);

        browseSrc.Click += (_, _) => Browse(src);
        browseDst.Click += (_, _) => Browse(dst);
        browseOut.Click += (_, _) => Browse(outDir);
        start.Click += async (_, _) => await RunAsync();
        pause.Click += (_, _) => TogglePause();
        cancel.Click += (_, _) => cts?.Cancel();
        grid.ColumnHeaderMouseClick += (_, e) => SortBy(grid.Columns[e.ColumnIndex]);
        export.Click += (_, _) => Export();
        grid.CellFormatting += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.RowIndex < rows.Count && e.CellStyle != null) e.CellStyle.BackColor = ColorOf(rows[e.RowIndex].Stato);
        };
    }

    static void AddRow(TableLayoutPanel t, int row, string label, TextBox box, Button browse)
    {
        t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        t.Controls.Add(box, 1, row);
        t.Controls.Add(browse, 2, row);
    }

    void Browse(TextBox box)
    {
        using var dlg = new FolderBrowserDialog { InitialDirectory = box.Text, UseDescriptionForTitle = true, Description = "Scegli la cartella" };
        if (dlg.ShowDialog(this) == DialogResult.OK) box.Text = dlg.SelectedPath;
    }

    static Color ColorOf(string stato) => stato switch
    {
        Integrity.Integro => Color.FromArgb(220, 245, 220),
        Integrity.Diverso or Integrity.Danneggiato => Color.FromArgb(255, 210, 210),
        Integrity.Mancante or Integrity.NonLeggibile => Color.FromArgb(255, 235, 200),
        _ => Color.FromArgb(220, 230, 255), // Extra
    };

    void SetBusy(bool busy)
    {
        src.Enabled = dst.Enabled = outDir.Enabled = move.Enabled = dedupPanel.Enabled = !busy;
        browseSrc.Enabled = browseDst.Enabled = browseOut.Enabled = start.Enabled = !busy;
        pause.Enabled = cancel.Enabled = busy;
        export.Enabled = exportType.Enabled = !busy && rows.Count > 0;
        running.Set();
        pause.Text = "Pausa";
    }

    void TogglePause()
    {
        if (running.IsSet)
        {
            running.Reset();
            pause.Text = "Riprendi";
            summary.Text += "   (in pausa)";
        }
        else
        {
            running.Set();
            pause.Text = "Pausa";
            summary.Text = summary.Text.Replace("   (in pausa)", "");
        }
    }

    void SortBy(DataGridViewColumn col)
    {
        if (rows.Count == 0) return;
        sortDescending = col == sortColumn && !sortDescending;
        if (sortColumn != null) sortColumn.HeaderCell.SortGlyphDirection = SortOrder.None;
        sortColumn = col;
        Func<Row, string?> key = col.DataPropertyName switch
        {
            nameof(Row.Stato) => r => r.Stato,
            nameof(Row.HashOrigine) => r => r.HashOrigine,
            nameof(Row.HashCopia) => r => r.HashCopia,
            nameof(Row.Errore) => r => r.Errore,
            nameof(Row.Ripristino) => r => r.Ripristino,
            _ => r => r.Percorso,
        };
        int dir = sortDescending ? -1 : 1;
        var cmp = StringComparer.CurrentCultureIgnoreCase;
        // Ties fall back to the path, so e.g. sorting by status keeps files in path order.
        rows.Sort((x, y) =>
        {
            int c = cmp.Compare(key(x), key(y));
            return c != 0 ? dir * c : cmp.Compare(x.Percorso, y.Percorso);
        });
        col.HeaderCell.SortGlyphDirection = sortDescending ? SortOrder.Descending : SortOrder.Ascending;
        ((CurrencyManager)grid.BindingContext![rows]).Refresh(); // list sorted in place: redraw from it
    }

    async Task RunAsync()
    {
        string s = src.Text.Trim(), d = dst.Text.Trim(), o = outDir.Text.Trim();
        bool mv = move.Checked && o != "";
        Dedup? dd = dedup.Checked ? new((DedupRule)dedupRule.SelectedIndex, (long)dedupMinMb.Value * 1024 * 1024) : null;
        if (Integrity.CheckPaths(s, d, o) is string error)
        {
            MessageBox.Show(this, error, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (mv && MessageBox.Show(this,
                "I file recuperabili verranno SPOSTATI nella cartella di output e rimossi da Origine/Copia " +
                "(dei file identici resta la versione nella Copia). I file irrecuperabili non vengono toccati.\n\nContinuare?",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;
        rows = [];
        grid.DataSource = null;
        bar.Value = 0;
        summary.Text = "Scansione delle cartelle...";
        SetBusy(true);
        cts = new CancellationTokenSource();
        var token = cts.Token;
        var progress = new Progress<(string Fase, int Done, int Total)>(p =>
        {
            bar.Value = p.Total == 0 ? 0 : (int)(1000L * p.Done / p.Total);
            summary.Text = $"{p.Fase}: {p.Done:N0} / {p.Total:N0} file";
        });
        savedBytes = 0;
        List<Row>? result = null; // kept outside the task: if restore is cancelled, what was already done is still shown
        string? note = null;
        try
        {
            await Task.Run(async () =>
            {
                result = await Integrity.CompareAsync(s, d, progress, token, running);
                if (o != "") savedBytes = await Restore.RunAsync(result, s, d, o, mv, dd, progress, token, running);
            });
        }
        catch (OperationCanceledException)
        {
            note = "Operazione annullata.";
        }
        catch (Exception ex)
        {
            note = "Errore.";
            MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            cts.Dispose();
            cts = null;
            if (result != null) ShowResults(result);
            if (note != null) summary.Text = result == null ? note : note + "   " + summary.Text;
            SetBusy(false);
        }
    }

    void ShowResults(List<Row> result)
    {
        rows = result;
        sortColumn = null;
        grid.DataSource = rows;
        foreach (DataGridViewColumn c in grid.Columns) c.SortMode = DataGridViewColumnSortMode.Programmatic;
        grid.Columns[nameof(Row.Percorso)]!.FillWeight = 300;
        grid.Columns[nameof(Row.Errore)]!.FillWeight = 200;
        grid.Columns[nameof(Row.Ripristino)]!.FillWeight = 200;
        bar.Value = bar.Maximum;
        var counts = rows.CountBy(r => r.Stato).ToDictionary();
        summary.Text = $"Totale: {rows.Count:N0}   " + string.Join("   ",
            Integrity.Stati.Select(st => $"{st}: {counts.GetValueOrDefault(st):N0}"));
        var done = rows.Where(r => r.Ripristino != null).ToList();
        if (done.Count == 0) return;
        int errors = done.Count(r => r.Ripristino!.Contains("Errore")), left = done.Count(r => r.Ripristino!.StartsWith(Restore.Left)),
            dups = done.Count(r => r.Ripristino!.StartsWith("Non copiato"));
        string saved = savedBytes >= 1L << 30 ? $"{savedBytes / (double)(1L << 30):N2} GB" : $"{savedBytes / (double)(1L << 20):N1} MB";
        summary.Text += $"   |   Ripristinati: {done.Count - errors - left - dups:N0}   Lasciati indietro: {left:N0}   Errori: {errors:N0}" +
            (dups > 0 ? $"   Duplicati non copiati: {dups:N0} ({saved} risparmiati)" : "");
    }

    void Export()
    {
        var (name, match) = Integrity.ExportTypes[exportType.SelectedIndex];
        var selected = rows.Where(match).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, $"Nessun file del tipo \"{name}\".", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        string slug = string.Join("-", name.ToLowerInvariant().Split(' ', ':').Where(w => w != ""));
        using var dlg = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = $"verifica-{slug}-{DateTime.Now:yyyyMMdd-HHmmss}.csv" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try { Integrity.WriteCsv(dlg.FileName, selected); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}
