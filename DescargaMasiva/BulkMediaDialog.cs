using System.Diagnostics;
using System.Text;

namespace ESDERomCleaner;

// Descarga masiva de medios de ScreenScraper para uno o varios sistemas de la colección.
// Qué se marca al abrir la descarga masiva: lo último que se eligió, solo los metadatos (categorizar), o lo último que se eligió más los metadatos.
internal enum BulkPreset { Saved, MetadataOnly, WithMetadata, MediaOnly, ImageOnly, VideoOnly }

internal sealed class BulkMediaDialog : LocalizedForm
{
    private readonly IReadOnlyList<RomRow> roms;
    private readonly string root;
    private readonly TraceLog trace;
    private readonly bool defaultNormalizedVideo;
    private readonly bool gamelistBackups;
    private ScreenScraperCredentials credentials;
    private List<SsSystem> ssSystems = new();
    private CancellationTokenSource? cts;
    private bool running;
    private bool updating;
    // Mientras se calcula o se descarga no se pueden cambiar los sistemas marcados, pero la lista sigue activa para poder desplazarla.
    private bool systemsLocked;
    private readonly Stopwatch clock = new();
    // Avance total: se mide sobre las ROMs que tienen trabajo (las ya completas no cuentan) y se refresca cada segundo.
    private int plannedWork;
    private BulkMediaRunner? activeRunner;
    private string baseTitle = "";
    private readonly System.Windows.Forms.Timer uiTimer = new() { Interval = 300 };

    private readonly DataGridView systemsGrid = new();
    private readonly GroupBox systemsGroupBox = new() { Text = "Sistemas a los que se aplica", Dock = DockStyle.Fill };
    // Estado de la casilla de tres estados (marcada / vacía / parcial) de la cabecera de la primera columna; sustituye a los botones Seleccionar todos y Deseleccionar todos.
    private CheckState allSystemsState;
    private readonly Dictionary<string, CheckBox> folderChecks = new();
    private readonly CheckBox allMediaCheck = new() { Text = "Todos", AutoSize = true, AutoCheck = false, ThreeState = true, Margin = new Padding(6, 3, 3, 3) };
    private readonly RadioButton normalizedRadio = new() { Text = "Vídeo normalizado (más ligero, mejor para Android)", AutoSize = true, Margin = new Padding(26, 0, 3, 0) };
    private readonly RadioButton originalRadio = new() { Text = "Vídeo original (el de mayor calidad y tamaño)", AutoSize = true, Margin = new Padding(26, 0, 3, 0) };
    // Por cada elemento (metadatos y cada carpeta de medios, menos los idiomas): cómo se sustituye si ya existe en destino.
    private readonly Dictionary<string, (RadioButton No, RadioButton Always, RadioButton Smaller, RadioButton Larger)> replaceRadios = new();
    // Cuadro «Sobrescribir» sobre las columnas de sustitución; se pone en gris mientras se descarga, como el resto.
    private Label replaceHeader = null!;
    private readonly CheckBox onlyNoMediaCheck = new() { Text = "Solo las ROMs que no tienen imagen o vídeo", AutoSize = true, MaximumSize = new Size(520, 0), Margin = new Padding(6, 3, 3, 3) };
    private GapRows? gapRows;
    private readonly CheckBox searchNameCheck = new() { Text = "Si no se reconoce por hash, buscar por el nombre exacto del juego en su sistema", AutoSize = true, MaximumSize = new Size(520, 0), Margin = new Padding(6, 3, 3, 3) };
    // Los hilos los fija la membresía de ScreenScraper (se leen del servidor), no el usuario.
    private readonly Label threadsInfo = new() { AutoSize = true, MaximumSize = new Size(520, 0), Margin = new Padding(6, 6, 3, 3) };
    private readonly Button startButton = new() { Text = "Scrapear", AutoSize = true, MinimumSize = new Size(130, 30) };
    private readonly Button viewSummaryButton = new() { Text = "Ver resumen", AutoSize = true, MinimumSize = new Size(90, 30), Enabled = false };
    private readonly BulkDebugLog debugLog = new();
    private BulkDebugDialog? debugWindow;
    private readonly Button debugButton = new() { Text = "Registro…", AutoSize = true, MinimumSize = new Size(90, 30) };
    private readonly Button exportButton = new() { Text = "Exportar incidencias…", AutoSize = true, MinimumSize = new Size(90, 30), Enabled = false };
    private readonly Button closeButton = new() { Text = "Cerrar", AutoSize = true, MinimumSize = new Size(90, 30), DialogResult = DialogResult.Cancel };
    private readonly ScreenScraperQuotaStrip quotaStrip = new(showPending: false, cpuAtRight: true);
    // Animación del icono de la cabecera: la pala cava y va sacando imágenes (foto, vídeo, documento) en bucle mientras se descarga.
    private RaUi.ShovelAnimation? shovel;
    private PictureBox? bannerIcon;
    private readonly System.Windows.Forms.Timer iconTimer = new() { Interval = 140 };
    private DateTime digStartedAt;

    private void AnimateShovel()
    {
        if (shovel is null || bannerIcon is null) return;
        double seconds = (DateTime.Now - digStartedAt).TotalSeconds;
        bannerIcon.Image = shovel.Frames[(int)(seconds * 7) % shovel.Frames.Length]; // unos 7 fotogramas por segundo, en bucle
    }
    private readonly Label summaryLabel = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, AutoEllipsis = true, Tag = "noloc" };
    private readonly Label statusLabel = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, AutoEllipsis = true, Tag = "noloc" };
    private readonly ProgressBar progressBar = new() { Dock = DockStyle.Fill, Minimum = 0, Maximum = 100 };
    private readonly DataGridView issuesGrid = new();
    private readonly DataGridView progressGrid = new(); // progreso por tipo de medio, en la columna derecha
    // La tabla de incidencias está oculta por defecto: el botón «?» muestra cuántas hay y, al pulsarlo, la despliega (y la oculta de nuevo).
    private readonly Button issuesButton = new() { Text = "?  0", AutoSize = true, MinimumSize = new Size(64, 30), Enabled = false, FlatStyle = FlatStyle.Flat, Tag = "noloc" };
    private GroupBox? issuesGroupBox;
    private TableLayoutPanel? mainLayout;
    private bool issuesShown;
    private const int IssuesRowHeight = 170;

    public bool CollectionChanged { get; private set; }

    // Abre el scrapeo de una sola ROM (doble clic en una incidencia) sobre este formulario; devuelve si cambió algún medio o metadato.
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<RomRow, IWin32Window, (bool Media, bool Metadata)>? OpenSingleHandler { get; set; }
    public bool MetadataChanged { get; private set; }

    private readonly HashSet<string> preselectedSystems;

    public BulkMediaDialog(IReadOnlyList<RomRow> roms, string root, TraceLog trace, bool defaultNormalizedVideo, bool gamelistBackups, IEnumerable<string>? preselected = null, BulkPreset preset = BulkPreset.Saved)
    {
        preselectedSystems = new HashSet<string>(preselected ?? [], StringComparer.OrdinalIgnoreCase);
        this.gamelistBackups = gamelistBackups;
        this.roms = roms;
        this.root = root;
        this.trace = trace;
        this.defaultNormalizedVideo = defaultNormalizedVideo;
        credentials = ScreenScraperCredentialStore.Load();
        Text = baseTitle = "Descarga masiva de medios — ScreenScraper";
        Redraw.EnableDoubleBuffer(summaryLabel); Redraw.EnableDoubleBuffer(statusLabel); // sin parpadeo al repintar el texto
        uiTimer.Tick += (_, _) => RefreshProgress();
        FormClosed += (_, _) => uiTimer.Dispose();
        // Más alta que antes (858): la tabla de progreso lleva hasta 12 tipos de medio y el TOTAL, y este debe verse sin desplazarse. Con una pantalla más baja se ajusta a su área útil.
        int usableHeight = Screen.FromPoint(Cursor.Position).WorkingArea.Height;
        Width = 1220; Height = Math.Min(960, usableHeight - 10); MinimumSize = new Size(1000, Math.Min(860, usableHeight - 10));
        StartPosition = FormStartPosition.CenterParent;
        CancelButton = closeButton;
        BuildLayout();
        ApplySettings(BulkMediaSettings.Load(defaultNormalizedVideo));
        if (preset == BulkPreset.MetadataOnly) foreach (var pair in folderChecks) pair.Value.Checked = pair.Key == "metadata";
        else if (preset == BulkPreset.WithMetadata) folderChecks["metadata"].Checked = true;
        else if (preset == BulkPreset.ImageOnly) foreach (var pair in folderChecks) pair.Value.Checked = pair.Key == ImageSettings.Folder;
        else if (preset == BulkPreset.VideoOnly) foreach (var pair in folderChecks) pair.Value.Checked = pair.Key == "videos";
        else if (preset == BulkPreset.MediaOnly) foreach (var pair in folderChecks) pair.Value.Checked = pair.Key == ImageSettings.Folder || pair.Key == "videos";
        FillSystems();

        // Doble clic en cualquier parte de la fila (menos en su casilla, que ya responde a cada clic) marca o desmarca el sistema.
        systemsGrid.CellDoubleClick += (_, e) =>
        {
            if (systemsLocked || e.RowIndex < 0 || (e.ColumnIndex == 0 && GridChecks.OnGlyph(systemsGrid, 0, e.RowIndex))) return;
            systemsGrid.EndEdit();
            var cell = systemsGrid.Rows[e.RowIndex].Cells["use"];
            if (!cell.ReadOnly) cell.Value = cell.Value is not true;
        };
        systemsGrid.CellBeginEdit += (_, e) => { if (systemsLocked) e.Cancel = true; };
        systemsGrid.CellPainting += PaintSystemProgress;
        systemsGrid.CellPainting += (_, e) =>
        {
            if (e.RowIndex != -1 || e.ColumnIndex != 0) return;
            e.Paint(e.ClipBounds, DataGridViewPaintParts.All & ~DataGridViewPaintParts.ContentForeground);
            var state = allSystemsState switch
            {
                CheckState.Checked => System.Windows.Forms.VisualStyles.CheckBoxState.CheckedNormal,
                CheckState.Indeterminate => System.Windows.Forms.VisualStyles.CheckBoxState.MixedNormal,
                _ => System.Windows.Forms.VisualStyles.CheckBoxState.UncheckedNormal
            };
            CheckBoxRenderer.DrawCheckBox(e.Graphics!, new Point(e.CellBounds.X + 6, e.CellBounds.Y + (e.CellBounds.Height - 13) / 2), state);
            TextRenderer.DrawText(e.Graphics!, Loc.T("Todos"), e.CellStyle!.Font, new Rectangle(e.CellBounds.X + 24, e.CellBounds.Y, e.CellBounds.Width - 24, e.CellBounds.Height), e.CellStyle.ForeColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            e.Handled = true;
        };
        systemsGrid.ColumnHeaderMouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.ColumnIndex == 0 && !systemsLocked) SetAllSystems(allSystemsState != CheckState.Checked);
        };
        systemsGrid.CurrentCellDirtyStateChanged += (_, _) => { if (systemsGrid.IsCurrentCellDirty) systemsGrid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        systemsGrid.CellValueChanged += (_, e) => { if (!updating && e.RowIndex >= 0 && e.ColumnIndex == 0) UpdateSystemsCount(); };
        foreach (var element in folderChecks.Values) element.CheckedChanged += (_, _) => UpdateDependentControls();
        allMediaCheck.Click += (_, _) =>
        {
            // Sin esta protección cada casilla marcada volvía a recalcular la general y el resto se hacía una a una.
            bool value = allMediaCheck.CheckState != CheckState.Checked;
            bulkChanging = true;
            try { foreach (var check in folderChecks.Values) check.Checked = value; }
            finally { bulkChanging = false; }
            SyncAllMediaCheck();
        };
        foreach (var check in folderChecks.Values) check.CheckedChanged += (_, _) => SyncAllMediaCheck();
        SyncAllMediaCheck();
        UpdateDependentControls(); // los ajustes guardados se aplicaron antes de enganchar los eventos: se sincroniza el estado inicial de las opciones
        // Un solo botón: «Scrapear» empieza la descarga y, mientras está en marcha, pasa a ser «Detener» y la cancela (con su confirmación).
        startButton.Click += async (_, _) =>
        {
            if (running) { if (!CancelConfirm.Ask(this, "la descarga masiva de medios")) return; cts?.Cancel(); SetStatus("Cancelando…"); return; }
            await StartAsync();
        };
        exportButton.Click += (_, _) => ExportIssues();
        debugButton.Click += (_, _) => OpenDebugWindow();
        viewSummaryButton.Click += (_, _) => ShowResult();
        Shown += async (_, _) =>
        {
            // Sin credenciales se ofrece registrarlas (o darse de alta) antes de seguir.
            ClearSystemsFocus();
            credentials = ScreenScraperAccount.Ensure(this, trace, credentials);
            await LoadSsSystemsAsync();
            ClearSystemsFocus();
        };
        FormClosing += (_, e) =>
        {
            if (!running) return;
            if (!CancelConfirm.Ask(this, "la descarga masiva de medios")) { e.Cancel = true; return; }
            cts?.Cancel();
            SetStatus("Terminando el elemento en curso; cierra de nuevo cuando acabe.");
            e.Cancel = true;
        };
    }

    private void BuildLayout()
    {
        // ---- Sistemas
        systemsGrid.Dock = DockStyle.Fill;
        systemsGrid.AllowUserToAddRows = false;
        systemsGrid.AllowUserToDeleteRows = false;
        systemsGrid.AllowUserToResizeRows = false;
        systemsGrid.RowHeadersVisible = false;
        systemsGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        systemsGrid.MultiSelect = false;
        systemsGrid.BackgroundColor = SystemColors.Window;
        systemsGrid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "use", HeaderText = "Todos", Width = 70, SortMode = DataGridViewColumnSortMode.NotSortable });
        systemsGrid.Columns.Add(SystemIconColumn.Create(30));
        systemsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "system", HeaderText = "Carpeta de ES-DE", Width = 150, ReadOnly = true });
        systemsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "ss", HeaderText = "Sistema en ScreenScraper", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, ReadOnly = true });
        systemsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "roms", HeaderText = "ROMs", Width = 70, ReadOnly = true, DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleCenter }, HeaderCell = { Style = { Alignment = DataGridViewContentAlignment.MiddleCenter } } });
        // Porcentaje (int) de ROMs terminadas del sistema en la descarga en curso o en la última; vacío si el sistema no entraba en ella.
        systemsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "progress", HeaderText = "Progreso", Width = 110, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable, HeaderCell = { Style = { Alignment = DataGridViewContentAlignment.MiddleCenter } } });
        Redraw.EnableDoubleBuffer(systemsGrid);

        var systemsLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 1 };
        systemsLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        systemsLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        systemsLayout.Controls.Add(systemsGrid, 0, 0);
        var systemsGroup = systemsGroupBox;
        systemsGroup.Controls.Add(systemsLayout);

        // ---- Medios (las carpetas de ES-DE)
        // Una fila por elemento: a la izquierda su casilla y a la derecha cómo se sustituye si ya existe en destino (Siempre / Nuevo es menor /
        // Nuevo es mayor). Los idiomas no llevan opciones de sustitución. El vídeo ocupa tres filas: la suya y, debajo, Normalizado y Original.
        var mediaFlow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = false, Margin = Padding.Empty, Padding = new Padding(0, 2, 0, 0) };
        mediaFlow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        mediaFlow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        mediaFlow.RowStyles.Add(new RowStyle(SizeType.Percent, 50)); // fila elástica superior (centra los controles)
        int mediaRow = 1;
        void AddElement(Control left, Control? right)
        {
            mediaFlow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            left.Anchor = AnchorStyles.Left;
            mediaFlow.Controls.Add(left, 0, mediaRow);
            if (right is not null) { right.Anchor = AnchorStyles.Left; mediaFlow.Controls.Add(right, 1, mediaRow); }
            else mediaFlow.SetColumnSpan(left, 2);
            mediaRow++;
        }
        FlowLayoutPanel ReplaceOptions(string element)
        {
            var no = new RadioButton { Text = "No", AutoSize = true, Margin = new Padding(0, 0, 12, 0) };
            var always = new RadioButton { Text = "Siempre", AutoSize = true, Margin = new Padding(0, 0, 12, 0) };
            var smaller = new RadioButton { Text = "Nuevo es menor", AutoSize = true, Checked = true, Margin = new Padding(0, 0, 12, 0) };
            var larger = new RadioButton { Text = "Nuevo es mayor", AutoSize = true, Margin = Padding.Empty };
            replaceRadios[element] = (no, always, smaller, larger);
            var panel = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, Padding = Padding.Empty };
            panel.Controls.Add(no);
            panel.Controls.Add(always);
            panel.Controls.Add(smaller);
            panel.Controls.Add(larger);
            return panel;
        }
        allMediaCheck.Margin = new Padding(6, 2, 3, 2);
        // Cabecera de las columnas de sustitución: un cuadro con borde fino y el texto centrado, tan ancho como las tres opciones.
        replaceHeader = new Label
        {
            Text = "Sobrescribir", AutoSize = false, Size = new Size(380, 22), TextAlign = ContentAlignment.MiddleCenter,
            BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 2, 0, 2)
        };
        // Pulsar el cuadro cambia a la vez todas las opciones: No → Siempre → Nuevo es menor → Nuevo es mayor → No… (si no están todas igual, empieza por No).
        replaceHeader.Cursor = Cursors.Hand;
        replaceHeader.Click += (_, _) =>
        {
            BulkReplace[] order = [BulkReplace.No, BulkReplace.Always, BulkReplace.NewSmaller, BulkReplace.NewLarger];
            var current = replaceRadios.Keys.Select(ReplaceOf).Distinct().ToList();
            var next = current.Count == 1 ? order[(Array.IndexOf(order, current[0]) + 1) % order.Length] : BulkReplace.No;
            foreach (var radios in replaceRadios.Values)
            {
                radios.No.Checked = next == BulkReplace.No;
                radios.Always.Checked = next == BulkReplace.Always;
                radios.Smaller.Checked = next == BulkReplace.NewSmaller;
                radios.Larger.Checked = next == BulkReplace.NewLarger;
            }
        };
        AddElement(allMediaCheck, replaceHeader);
        // Los metadatos son un elemento más de la lista.
        folderChecks["metadata"] = new CheckBox { Text = "Metadatos", AutoSize = true, Margin = new Padding(6, 2, 12, 2) };
        AddElement(folderChecks["metadata"], ReplaceOptions("metadata"));
        // Los idiomas de cada ROM se consultan a ScreenScraper y se guardan solo en la aplicación, para las reglas de curado por idioma.
        folderChecks["languages"] = new CheckBox { Text = "Idiomas (para el curado)", AutoSize = true, Margin = new Padding(6, 2, 12, 2) };
        AddElement(folderChecks["languages"], null);
        // El vídeo va el último: junto a su casilla, a la derecha, sus dos opciones (Normalizado y Original) una encima de la otra.
        foreach (var folder in EsDeMediaInstaller.Folders.Where(f => f.Folder != "videos").Concat(EsDeMediaInstaller.Folders.Where(f => f.Folder == "videos")))
        {
            string description = folder.Description.Replace(" (cartucho, disco)", "");
            string text = folder.Folder == "miximages"
                ? $"{description} ({folder.Folder}) — Recalbox v2"
                : folder.Folder == "videos" ? "Vídeo" : $"{description} ({folder.Folder})";
            var check = new CheckBox { Text = text, AutoSize = true, Margin = new Padding(6, 2, 12, 2) };
            folderChecks[folder.Folder] = check;
            if (folder.Folder != "videos") { AddElement(check, ReplaceOptions(folder.Folder)); continue; }
            normalizedRadio.Text = "Normalizado";
            originalRadio.Text = "Original";
            normalizedRadio.Margin = new Padding(0, 1, 3, 1);
            originalRadio.Margin = new Padding(0, 1, 3, 1);
            var videoOptions = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty, Padding = Padding.Empty };
            videoOptions.Controls.Add(normalizedRadio);
            videoOptions.Controls.Add(originalRadio);
            check.Anchor = AnchorStyles.Left;
            videoOptions.Anchor = AnchorStyles.Left;
            var videoCell = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, Padding = Padding.Empty };
            videoCell.Controls.Add(check);
            videoCell.Controls.Add(videoOptions);
            AddElement(videoCell, ReplaceOptions(folder.Folder));
        }
        mediaFlow.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // fila elástica inferior: los controles quedan arriba, sin huecos, y lo que sobre queda abajo
        mediaFlow.RowStyles[0] = new RowStyle(SizeType.Absolute, 0);  // sin fila elástica superior: antes empujaba los controles hacia el centro
        mediaFlow.RowCount = mediaRow + 1;
        var mediaGroup = new GroupBox { Text = "Medios a descargar", Dock = DockStyle.Fill };
        mediaGroup.Controls.Add(mediaFlow);
        int mediaHeight = mediaFlow.GetPreferredSize(new Size(720, 0)).Height + 28; // el grupo mide lo que sus controles: el resto de la columna es para la tabla de progreso

        // ---- Opciones
        var optionsFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = false };
        optionsFlow.Controls.Add(onlyNoMediaCheck);
        onlyNoMediaCheck.CheckedChanged += (_, _) => RefreshRomFilter();
        optionsFlow.Controls.Add(searchNameCheck);
        optionsFlow.Controls.Add(threadsInfo);
        var optionsGroup = new GroupBox { Text = "Opciones", Dock = DockStyle.Fill };
        // Los controles de las opciones van centrados verticalmente en su panel.
        optionsFlow.Dock = DockStyle.None; optionsFlow.AutoSize = true; optionsFlow.Anchor = AnchorStyles.Left;
        var optionsCenter = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 1, Margin = Padding.Empty };
        optionsCenter.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        optionsCenter.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        optionsCenter.Controls.Add(optionsFlow, 0, 0);
        optionsGroup.Controls.Add(optionsCenter);

        // ---- Progreso por tipo de medio: la misma tabla del resumen final, en vivo, al final de la columna
        progressGrid.Dock = DockStyle.Fill; progressGrid.ReadOnly = true; progressGrid.AllowUserToAddRows = false; progressGrid.AllowUserToDeleteRows = false; progressGrid.AllowUserToResizeRows = false;
        progressGrid.RowHeadersVisible = false; progressGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect; progressGrid.MultiSelect = false; progressGrid.TabStop = false;
        progressGrid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        RaUi.StyleGrid(progressGrid, 22, 24, selectionVisible: false);
        progressGrid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False; // un título largo no se parte en dos líneas: eso desalineaba la cabecera
        progressGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Tipo de medio", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 34, MinimumWidth = 120 });
        // «Tipo de medio» ocupa lo que sobra (puede cortarse); las demás se ajustan al contenido: el mayor entre su título ya traducido y el valor más largo que puede llevar.
        // Guardados, Sustituidos y Ya estaban van centradas; Antes, Ahora y Diferencia, a la derecha.
        foreach (var (header, align, sample) in new[]
        {
            ("Guardados", DataGridViewContentAlignment.MiddleCenter, "99.999"), ("Sustituidos", DataGridViewContentAlignment.MiddleCenter, "99.999"), ("Ya estaban", DataGridViewContentAlignment.MiddleCenter, "99.999"),
            ("Antes", DataGridViewContentAlignment.MiddleRight, "999,99 MB"), ("Ahora", DataGridViewContentAlignment.MiddleRight, "999,99 MB"), ("Diferencia", DataGridViewContentAlignment.MiddleRight, "+999,99 MB")
        })
        {
            int headerWidth = TextRenderer.MeasureText(Loc.T(header), progressGrid.Font).Width;
            int contentWidth = TextRenderer.MeasureText(sample, progressGrid.Font).Width;
            var column = new DataGridViewTextBoxColumn { HeaderText = header, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = Math.Max(headerWidth, contentWidth) + 20, DefaultCellStyle = new DataGridViewCellStyle { Alignment = align } };
            column.HeaderCell.Style.Alignment = align;
            progressGrid.Columns.Add(column);
        }
        var progressGroup = new GroupBox { Text = "Progreso por tipo de medio", Dock = DockStyle.Fill };
        progressGroup.Controls.Add(progressGrid);

        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
        right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        right.RowStyles.Add(new RowStyle(SizeType.Absolute, mediaHeight));
        right.RowStyles.Add(new RowStyle(SizeType.Absolute, 112));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.Controls.Add(mediaGroup, 0, 0);
        right.Controls.Add(optionsGroup, 0, 1);
        right.Controls.Add(progressGroup, 0, 2);

        // «Ampliar»: oculta el panel de opciones para que la tabla ocupe su sitio; «Restaurar» lo devuelve. Se recuerda la última elección.
        // Icono pegado a la derecha del título del panel: flecha arriba = ampliar, flecha abajo = restaurar.
        var expandButton = new ChevronButton();
        var expandTip = new ToolTip();
        progressGroup.Controls.Add(expandButton);
        expandButton.BringToFront();
        void PlaceExpandIcon() => expandButton.Location = new Point(8 + TextRenderer.MeasureText(progressGroup.Text, progressGroup.Font).Width + 10, 0);
        progressGroup.Resize += (_, _) => PlaceExpandIcon();
        progressGroup.TextChanged += (_, _) => PlaceExpandIcon();
        void ApplyExpanded(bool expanded)
        {
            right.SuspendLayout();
            right.RowStyles[1].Height = expanded ? 0 : 112;
            optionsGroup.Visible = !expanded;
            expandButton.Down = expanded;
            expandTip.SetToolTip(expandButton, Loc.T(expanded ? "Restaurar" : "Ampliar"));
            PlaceExpandIcon();
            right.ResumeLayout(true);
            AppSettings.Set("BulkProgressExpanded", expanded);
        }
        bool progressExpanded = AppSettings.Get("BulkProgressExpanded", false);
        expandButton.Click += (_, _) => { progressExpanded = !progressExpanded; ApplyExpanded(progressExpanded); };
        ApplyExpanded(progressExpanded);

        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        content.Controls.Add(systemsGroup, 0, 0);
        content.Controls.Add(right, 1, 0);

        // ---- Incidencias
        issuesGrid.Dock = DockStyle.Fill;
        issuesGrid.ReadOnly = true;
        issuesGrid.AllowUserToAddRows = false;
        issuesGrid.AllowUserToDeleteRows = false;
        issuesGrid.RowHeadersVisible = false;
        issuesGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        issuesGrid.BackgroundColor = SystemColors.Window;
        // Lista de incidencias más pequeña: letra de 8 pt, filas y cabecera bajas.
        var smallFont = new Font(Font.FontFamily, 8F);
        issuesGrid.DefaultCellStyle.Font = smallFont;
        issuesGrid.ColumnHeadersDefaultCellStyle.Font = smallFont;
        issuesGrid.RowTemplate.Height = 18;
        issuesGrid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        issuesGrid.ColumnHeadersHeight = 20;
        issuesGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "system", HeaderText = "Sistema", Width = 110 });
        issuesGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "rom", HeaderText = "ROM", Width = 330 });
        issuesGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "result", HeaderText = "Resultado", Width = 150 });
        issuesGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "detail", HeaderText = "Detalle", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        var issuesGroup = new GroupBox { Text = "Incidencias (ROMs no encontradas, encontradas por nombre, medios no disponibles y errores)", Dock = DockStyle.Fill };
        issuesGroup.Controls.Add(issuesGrid);
        issuesGrid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) OpenSingleScrape(issuesGrid.Rows[e.RowIndex]); };

        // ---- Botones
        var centerButtons = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.None, WrapContents = false, Margin = Padding.Empty };
        centerButtons.Controls.Add(issuesButton);
        centerButtons.Controls.Add(startButton);
        centerButtons.Controls.Add(debugButton);
        centerButtons.Controls.Add(exportButton);
        centerButtons.Controls.Add(viewSummaryButton);
        centerButtons.Controls.Add(closeButton);
        var buttons = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 1, Margin = Padding.Empty };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        buttons.Controls.Add(centerButtons, 0, 0);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(8, 6, 8, 4) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0)); // incidencias: oculta hasta que se pulsa «?»
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        issuesGroupBox = issuesGroup; mainLayout = layout; issuesGroup.Visible = false; exportButton.Visible = false;
        issuesButton.Click += (_, _) => { issuesShown = !issuesShown; ApplyIssuesView(); };
        issuesButton.Margin = new Padding(3, 3, 12, 3);
        layout.Controls.Add(content, 0, 0);
        layout.Controls.Add(summaryLabel, 0, 1);
        layout.Controls.Add(progressBar, 0, 2);
        layout.Controls.Add(statusLabel, 0, 3);
        layout.Controls.Add(issuesGroup, 0, 4);
        layout.Controls.Add(buttons, 0, 5);
        Controls.Add(layout);
        Controls.Add(quotaStrip);
        // Cabecera oscura como en los últimos formularios, con una pala en pixel art: quieta mientras no se descarga; al scrapear empieza a cavar y va sacando
        // imágenes en bucle.
        var banner = new RaHeader("Descarga masiva de medios", "Elige sistemas y medios: se descargan de ScreenScraper con los hilos que permite tu membresía.", 68, 48, logo: false);
        shovel = RaUi.ShovelFrames();
        bannerIcon = banner.Icon;
        bannerIcon.Image = shovel.Idle;
        iconTimer.Tick += (_, _) => AnimateShovel();
        FormClosed += (_, _) => iconTimer.Dispose();
        Controls.Add(banner);
    }

    private void ApplySettings(BulkMediaSettings settings)
    {
        foreach (var (folder, check) in folderChecks) check.Checked = settings.Folders.Contains(folder);
        normalizedRadio.Checked = settings.NormalizedVideo;
        originalRadio.Checked = !settings.NormalizedVideo;
        foreach (var (element, radios) in replaceRadios)
        {
            var policy = settings.Replace is not null && settings.Replace.TryGetValue(element, out var saved) && Enum.TryParse<BulkReplace>(saved, out var parsed) ? parsed : BulkReplace.NewSmaller;
            radios.No.Checked = policy == BulkReplace.No;
            radios.Always.Checked = policy == BulkReplace.Always;
            radios.Smaller.Checked = policy == BulkReplace.NewSmaller;
            radios.Larger.Checked = policy == BulkReplace.NewLarger;
        }
        searchNameCheck.Checked = settings.SearchByName;
        UpdateThreadsInfo();
        UpdateDependentControls();
    }

    // «Overwrite» queda por compatibilidad con lo ya guardado; la sustitución real va por elemento (Replace).
    private BulkMediaSettings CollectSettings() => new(
        folderChecks.Where(p => p.Value.Checked).Select(p => p.Key).ToArray(),
        normalizedRadio.Checked, BulkOverwrite.IfSizeDiffers, false, searchNameCheck.Checked,
        [])
    { Replace = replaceRadios.ToDictionary(p => p.Key, p => ReplaceOf(p.Key).ToString()) };

    private BulkReplace ReplaceOf(string element) =>
        !replaceRadios.TryGetValue(element, out var radios) ? BulkReplace.NewSmaller
        : radios.No.Checked ? BulkReplace.No : radios.Always.Checked ? BulkReplace.Always : radios.Larger.Checked ? BulkReplace.NewLarger : BulkReplace.NewSmaller;

    // La casilla general refleja si todos los elementos (medios y metadatos) están marcados.
    private bool bulkChanging;

    private void SyncAllMediaCheck()
    {
        if (bulkChanging) return;
        int marked = folderChecks.Values.Count(c => c.Checked);
        allMediaCheck.CheckState = marked == 0 ? CheckState.Unchecked : marked == folderChecks.Count ? CheckState.Checked : CheckState.Indeterminate;
    }

    private void UpdateDependentControls()
    {
        bool videos = folderChecks["videos"].Checked && !running;
        normalizedRadio.Enabled = originalRadio.Enabled = videos;
        // Las opciones de sustitución de cada elemento solo están activas si el elemento está marcado.
        foreach (var (element, radios) in replaceRadios)
            radios.No.Enabled = radios.Always.Enabled = radios.Smaller.Enabled = radios.Larger.Enabled = folderChecks[element].Checked && !running;
    }

    // ---- Sistemas

    // ROMs a las que se aplica la descarga: todas, o solo las que no tienen metadatos y/o las que no tienen imagen o vídeo (si se marcan las dos, las que les falte alguna cosa).
    private IReadOnlyList<RomRow> ActiveRoms
    {
        get
        {
            if (!onlyNoMediaCheck.Checked) return roms;
            gapRows ??= MediaGaps.Rows(root, roms);
            var gap = gapRows;
            return roms.Where(r => gap.NoMedia.Contains(r.Path)).ToList();
        }
    }

    // Al cambiar el filtro se recalcula la lista de sistemas conservando los que estaban marcados.
    private void RefreshRomFilter()
    {
        if (updating) return;
        foreach (DataGridViewRow row in systemsGrid.Rows)
        {
            string system = (string)row.Cells["system"].Value!;
            if (row.Cells["use"].Value is true) preselectedSystems.Add(system); else preselectedSystems.Remove(system);
        }
        FillSystems();
    }

    private void FillSystems()
    {
        updating = true;
        try
        {
            systemsGrid.Rows.Clear();
            foreach (var group in ActiveRoms.Where(r => r.Status == RomStatus.Ok && r.Path.Length > 0)
                                      .GroupBy(r => r.System, StringComparer.OrdinalIgnoreCase)
                                      .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                systemsGrid.Rows.Add(preselectedSystems.Contains(group.Key), SystemIconColumn.Icon(group.Key, 18), group.Key, "", group.Count());
        }
        finally { updating = false; }
        UpdateSystemsCount();
        ClearSystemsFocus();
    }

    // Al abrir no debe haber ninguna fila con el foco ni seleccionada (el grid pone la primera por defecto).
    private void ClearSystemsFocus()
    {
        systemsGrid.CurrentCell = null;
        systemsGrid.ClearSelection();
    }

    private async Task LoadSsSystemsAsync()
    {
        if (!credentials.HasDeveloper)
        {
            SetStatus("Faltan las credenciales de ScreenScraper: se configuran en Opciones › Credenciales de ScreenScraper.");
            return;
        }
        try
        {
            SetStatus("Cargando la lista de sistemas de ScreenScraper…");
            ssSystems = await new ScreenScraperClient(credentials).GetSystemsAsync(false, CancellationToken.None);
            await RefreshAccountAsync();
            updating = true;
            try
            {
                foreach (DataGridViewRow row in systemsGrid.Rows)
                {
                    var match = SsSystemResolver.Find(ssSystems, (string)row.Cells["system"].Value!);
                    row.Cells["ss"].Value = match is null ? "No reconocido: se omitirá" : $"{match.Name}";
                    if (match is null)
                    {
                        row.Cells["use"].Value = false;
                        row.Cells["use"].ReadOnly = true;
                        row.DefaultCellStyle.ForeColor = SystemColors.GrayText;
                    }
                }
            }
            finally { updating = false; }
            UpdateSystemsCount();
            SetStatus("Marca los sistemas y los medios que quieres descargar y pulsa «Scrapear».");
        }
        catch (Exception ex) { SetStatus("No se pudo cargar la lista de sistemas: " + ex.Message); }
    }

    // Lee del servidor cuántos hilos permite hoy la cuenta (la lectura guardada puede ser de antes de ampliarla).
    private async Task RefreshAccountAsync()
    {
        try { await new ScreenScraperClient(credentials).RefreshUserAsync(CancellationToken.None); }
        catch { /* si falla, se sigue con lo último que se leyó */ }
        UpdateThreadsInfo();
    }

    private static int Threads() => Math.Max(1, ScreenScraperQuota.MaxThreads);

    private void UpdateThreadsInfo()
    {
        int allowed = ScreenScraperQuota.MaxThreads;
        threadsInfo.Text = allowed > 0
            ? $"Peticiones en paralelo: {allowed} (según tu membresía de ScreenScraper)"
            : "Peticiones en paralelo: se leerán de tu cuenta al conectar (por ahora 1)";
    }

    // ---- Progreso por sistema (columna «Progreso»)

    // Sistemas de la descarga en curso, en el orden en que se procesan, y el que va ahora (resaltado en la lista).
    private List<string> progressSystems = [];
    private string currentSystem = "";
    private Font? currentSystemFont;

    private void StartSystemProgress(List<string> systems)
    {
        progressSystems = systems.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
        currentSystem = "";
        var selected = new HashSet<string>(systems, StringComparer.OrdinalIgnoreCase);
        foreach (DataGridViewRow row in systemsGrid.Rows)
            row.Cells["progress"].Value = selected.Contains((string)row.Cells["system"].Value!) ? 0 : null;
    }

    // «finished» = la descarga ha acabado o se ha detenido: se quita el resaltado y cada barra se queda donde llegó.
    private void UpdateSystemProgress(BulkSummary s, bool finished)
    {
        var rows = new Dictionary<string, DataGridViewRow>(StringComparer.OrdinalIgnoreCase);
        foreach (DataGridViewRow row in systemsGrid.Rows) rows[(string)row.Cells["system"].Value!] = row;
        string current = "";
        foreach (string system in progressSystems)
        {
            if (!rows.TryGetValue(system, out var row)) continue;
            int total = Convert.ToInt32(row.Cells["roms"].Value), done = s.FinishedBySystem.GetValueOrDefault(system);
            int percent = total > 0 ? Math.Clamp((int)(done * 100L / total), 0, 100) : 0;
            if (row.Cells["progress"].Value is not int shown || shown != percent) row.Cells["progress"].Value = percent;
            if (!finished && current.Length == 0 && done < total) current = system;
        }
        if (current == currentSystem) return;
        if (rows.TryGetValue(currentSystem, out var previous)) { previous.DefaultCellStyle.BackColor = Color.Empty; previous.DefaultCellStyle.Font = null; }
        currentSystem = current;
        if (!rows.TryGetValue(current, out var active)) return;
        active.DefaultCellStyle.BackColor = Color.FromArgb(255, 243, 205);
        active.DefaultCellStyle.Font = currentSystemFont ??= new Font(systemsGrid.Font, FontStyle.Bold);
        // La lista solo se mueve al cambiar de sistema: entre medias se respeta el desplazamiento del usuario.
        int visible = systemsGrid.DisplayedRowCount(false);
        if (visible > 0 && !active.Displayed || active.Index >= systemsGrid.FirstDisplayedScrollingRowIndex + visible)
            try { systemsGrid.FirstDisplayedScrollingRowIndex = Math.Max(0, active.Index - visible / 2); }
            catch (InvalidOperationException) { /* la lista está oculta o sin alto: no hay nada que desplazar */ }
    }

    private void PaintSystemProgress(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex < 0 || systemsGrid.Columns[e.ColumnIndex].Name != "progress") return;
        if (e.Value is not int percent) return;
        e.Paint(e.ClipBounds, DataGridViewPaintParts.All & ~DataGridViewPaintParts.ContentForeground);
        var bar = Rectangle.Inflate(e.CellBounds, -6, -4);
        using (var back = new SolidBrush(Color.FromArgb(232, 232, 232))) e.Graphics!.FillRectangle(back, bar);
        using (var fill = new SolidBrush(percent >= 100 ? Color.FromArgb(143, 209, 158) : Color.FromArgb(255, 200, 97)))
            e.Graphics!.FillRectangle(fill, new Rectangle(bar.X, bar.Y, bar.Width * percent / 100, bar.Height));
        bool isCurrent = currentSystem.Length > 0 && currentSystem.Equals(systemsGrid.Rows[e.RowIndex].Cells["system"].Value as string, StringComparison.OrdinalIgnoreCase);
        if (percent > 0 || isCurrent)
            TextRenderer.DrawText(e.Graphics!, percent >= 100 ? "✓ 100 %" : $"{percent} %", e.CellStyle!.Font, bar, Color.Black, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        e.Handled = true;
    }

    private void SetAllSystems(bool value)
    {
        // La celda con el foco puede seguir en modo edición (tras pulsar su casilla) y conservar su valor anterior: se cierra la edición antes.
        systemsGrid.EndEdit();
        updating = true;
        try
        {
            foreach (DataGridViewRow row in systemsGrid.Rows)
                if (!row.Cells["use"].ReadOnly) row.Cells["use"].Value = value;
        }
        finally { updating = false; }
        UpdateSystemsCount();
    }

    private List<string> SelectedSystems() => systemsGrid.Rows.Cast<DataGridViewRow>()
        .Where(r => r.Cells["use"].Value is true && !r.Cells["use"].ReadOnly)
        .Select(r => (string)r.Cells["system"].Value!).ToList();

    private void UpdateSystemsCount()
    {
        var rows = systemsGrid.Rows.Cast<DataGridViewRow>().Where(r => r.Cells["use"].Value is true && !r.Cells["use"].ReadOnly).ToList();
        int selectable = systemsGrid.Rows.Cast<DataGridViewRow>().Count(r => !r.Cells["use"].ReadOnly);
        allSystemsState = rows.Count == 0 ? CheckState.Unchecked : rows.Count == selectable ? CheckState.Checked : CheckState.Indeterminate;
        systemsGrid.InvalidateCell(0, -1);
        int romCount = rows.Sum(r => Convert.ToInt32(r.Cells["roms"].Value));
        systemsGroupBox.Text = rows.Count == 0 ? "Sistemas a los que se aplica" : $"Sistemas a los que se aplica — {rows.Count} marcados · {romCount:N0} ROMs";
    }

    // ---- Ejecución

    private BulkMediaOptions BuildOptions(List<string> systems)
    {
        var folders = EsDeMediaInstaller.Folders.Where(f => folderChecks[f.Folder].Checked).ToList();
        // La sustitución va por elemento (metadatos y cada carpeta de medios); «Overwrite» solo importa para el modo antiguo, que aquí no se usa.
        var replace = replaceRadios.Keys.ToDictionary(k => k, ReplaceOf);
        return new BulkMediaOptions(root, ActiveRoms, ssSystems, systems, folders, normalizedRadio.Checked, BulkOverwrite.IfSizeDiffers, false, searchNameCheck.Checked, Threads(), folderChecks["metadata"].Checked, gamelistBackups, folderChecks["languages"].Checked)
        { Replace = replace };
    }

    private async Task StartAsync()
    {
        if (!credentials.HasDeveloper) { QuietMessage.Show(this, "Descarga masiva", "Faltan las credenciales de ScreenScraper: se configuran en Opciones › Credenciales de ScreenScraper de la ventana principal."); return; }
        if (ssSystems.Count == 0) { QuietMessage.Show(this, "Descarga masiva", "Todavía no se ha cargado la lista de sistemas de ScreenScraper. Espera un momento o revisa las credenciales."); return; }
        var systems = SelectedSystems();
        if (systems.Count == 0) { QuietMessage.Show(this, "Descarga masiva", "Marca al menos un sistema."); return; }
        if (!folderChecks.Values.Any(c => c.Checked)) { QuietMessage.Show(this, "Descarga masiva", "Marca al menos un tipo de medio."); return; }

        CollectSettings().Save();
        // Los hilos dependen de la membresía: se vuelven a leer del servidor por si ha cambiado desde que se abrió el formulario.
        SetStatus("Leyendo los datos de tu cuenta de ScreenScraper…");
        await RefreshAccountAsync();
        var options = BuildOptions(systems);

        SetStatus("Calculando el trabajo pendiente…");
        SetRunning(true, planning: true);
        BulkPlan plan;
        try { plan = await Task.Run(() => BulkMediaRunner.Plan(options)); }
        finally { SetRunning(false); }

        plannedWork = plan.RomsWithWork;
        SetStatus("Trabajo calculado."); // sin esto se queda el texto «Calculando…» si luego no se descarga nada
        if (plan.Roms == 0)
        {
            SetStatus("Los sistemas marcados no tienen ROMs que procesar.");
            return;
        }
        var counts = ActiveRoms.Where(r => r.Status == RomStatus.Ok && r.Path.Length > 0)
            .GroupBy(r => r.System, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var rows = systems.Select(s => (s, counts.GetValueOrDefault(s))).ToList();
        // Elementos marcados agrupados por cómo se sustituyen si ya existen en destino.
        var marked = options.Folders.Select(f => f.Folder).Concat(options.Metadata ? ["metadata"] : []).ToList();
        string Group(BulkReplace policy) => string.Join(", ", marked.Where(e => options.ReplaceFor(e) == policy).Select(e => e == "metadata" ? "metadatos" : e));
        var replaceLines = new List<string>();
        if (Group(BulkReplace.No).Length > 0) replaceLines.Add($"No se sustituye lo que ya existe (solo se descarga lo que falta): {Group(BulkReplace.No)}.");
        if (Group(BulkReplace.Always).Length > 0) replaceLines.Add($"SE SUSTITUYE SIEMPRE: {Group(BulkReplace.Always)}.");
        if (Group(BulkReplace.NewSmaller).Length > 0) replaceLines.Add($"Se sustituye solo si el nuevo es menor: {Group(BulkReplace.NewSmaller)}.");
        if (Group(BulkReplace.NewLarger).Length > 0) replaceLines.Add($"Se sustituye solo si el nuevo es mayor: {Group(BulkReplace.NewLarger)}.");
        var footer = new List<string>
        {
            "Si ya existe en destino (lo sustituido no se conserva):",
            $"Si no se reconoce por hash: {(options.SearchByName ? "se busca por el nombre del juego" : "se anota como no encontrada")}."
        };
        footer.InsertRange(1, replaceLines);
        if (plan.UnresolvedSystems > 0) footer.Add($"{plan.UnresolvedSystems} sistema(s) no reconocidos en ScreenScraper se omiten.");
        if (plan.RomsWithWork == 0)
        {
            footer.Add("No hay nada pendiente.");
            using var info = new BulkConfirmDialog(rows, footer, "Aceptar", confirm: false);
            info.ShowDialog(this);
            SetStatus("No hay nada pendiente: lo pedido ya está en destino (o en el índice de idiomas).");
            return;
        }
        // Sin formulario de confirmación: al pulsar «Scrapear» la descarga empieza directamente.

        cts?.Dispose();
        cts = new CancellationTokenSource();
        issuesGrid.Rows.Clear(); UpdateExportButton();
        clock.Restart();
        etaComputedAtSeconds = -1000;
        etaText = "calculando…";
        StartSystemProgress(systems);
        SetRunning(true);
        var status = new Progress<BulkStatus>(OnStatus);
        var issues = new Progress<BulkIssue>(i =>
        {
            // El detalle completo queda también como tooltip por si no cabe en la columna.
            var gridRow = issuesGrid.Rows[issuesGrid.Rows.Add(i.System, i.Rom, i.Result, i.Detail)];
            gridRow.Cells["detail"].ToolTipText = i.Detail;
            gridRow.Cells["rom"].ToolTipText = i.Rom;
            UpdateExportButton();
        });
        var runner = new BulkMediaRunner(options, credentials, trace, status, issues) { Debug = debugLog.Add };
        activeRunner = runner;
        uiTimer.Start();
        try { await runner.RunAsync(cts.Token); }
        catch (Exception ex)
        {
            trace.Add("bulk_media_error", ex.Message);
            SetStatus("Error: " + ex.Message);
        }
        finally
        {
            clock.Stop();
            uiTimer.Stop();
            activeRunner = null;
            CollectionChanged |= runner.CollectionChanged;
            MetadataChanged |= runner.MetadataChanged;
            UpdateSystemProgress(runner.Summary, finished: true);
            SetRunning(false);
        }
        Text = baseTitle; shownPercent = -1;
        SetSummary(SummaryText(runner.Summary));
        string result = runner.Summary.StoppedReason.Length > 0 ? "⚠ Detenida antes de terminar: los resultados son parciales. " + runner.Summary.StoppedReason : "Descarga terminada.";
        SetStatus(result);
        progressBar.Value = runner.Summary.StoppedReason.Length == 0 ? 100 : Percent(runner.Summary);
        lastResult = (result, SummaryText(runner.Summary), runner.Summary);
        viewSummaryButton.Enabled = true;
        ShowResult();
    }

    private (string Headline, string Counters, BulkSummary Summary)? lastResult;

    private void ShowResult()
    {
        if (lastResult is not { } r) return;
        using var dialog = new BulkResultDialog(r.Headline, r.Counters, r.Summary);
        dialog.ShowDialog(this);
    }

    // El estado llega muchas veces por segundo (una por paso de cada ROM): se guarda el último y la interfaz lo pinta a ritmo fijo desde el temporizador,
    // en lugar de reescribir las etiquetas y el título en cada aviso (eso las hacía parpadear o no dejaba leerlas).
    private string pendingStatus = "";
    private bool statusDirty;
    private string shownStatus = "", shownSummary = "", shownTitle = "";
    private int shownPercent = -1;

    private void OnStatus(BulkStatus s)
    {
        pendingStatus = s.Text; statusDirty = true;
    }

    // Asigna el texto solo si cambia, ya traducido una sola vez.
    private void SetStatus(string text)
    {
        string translated = Loc.T(text);
        if (translated == shownStatus) return;
        shownStatus = translated; statusLabel.Text = translated;
    }

    private void SetSummary(string text)
    {
        string translated = Loc.T(text);
        if (translated == shownSummary) return;
        shownSummary = translated; summaryLabel.Text = translated;
    }

    // ROMs con trabajo ya terminadas sobre las que tenían trabajo al empezar.
    private int FinishedWork(BulkSummary s) => Math.Max(0, s.RomsFinished - s.AlreadyComplete);

    private int Percent(BulkSummary s) => plannedWork > 0 ? Math.Clamp(FinishedWork(s) * 100 / plannedWork, 0, 100) : 0;

    // Resumen, barra de progreso y título de la ventana con el avance total.
    private void RefreshProgress()
    {
        if (activeRunner is null) return;
        var s = activeRunner.Summary;
        int percent = Percent(s);
        if (percent != shownPercent) { shownPercent = percent; progressBar.Value = percent; Text = $"{baseTitle} — {percent} %"; }
        SetSummary(SummaryText(s));
        UpdateSystemProgress(s, finished: false);
        if (statusDirty) { statusDirty = false; SetStatus(pendingStatus); }
    }

    private static string FormatSpan(TimeSpan span) => $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}";

    // Tiempo restante a partir del ritmo medio de las ROMs con trabajo ya terminadas; hasta tener datos suficientes, «calculando…».
    private string RemainingText(TimeSpan elapsed, int finished)
    {
        if (plannedWork - finished <= 0) return "0:00:00";
        if (finished < 2 || elapsed.TotalSeconds < 5) return "calculando…";
        // La estimación varía mucho de un momento a otro: se recalcula solo cada 5 segundos y entre medias se mantiene el último valor.
        if (elapsed.TotalSeconds - etaComputedAtSeconds >= 5)
        {
            etaText = "~" + FormatSpan(TimeSpan.FromSeconds(elapsed.TotalSeconds * (plannedWork - finished) / finished));
            etaComputedAtSeconds = elapsed.TotalSeconds;
        }
        return etaText;
    }

    private double etaComputedAtSeconds = -1000;
    private string etaText = "calculando…";

    // Tabla de progreso por tipo de medio: una fila por cada carpeta marcada (o con actividad) y el total, con los mismos datos que el resumen final.
    private void FillProgressGrid(BulkSummary s)
    {
        Dictionary<string, BulkFolderStats> copy;
        lock (s.ByFolder) copy = s.ByFolder.ToDictionary(p => p.Key, p => new BulkFolderStats { Files = p.Value.Files, Replaced = p.Value.Replaced, Identical = p.Value.Identical, BytesBefore = p.Value.BytesBefore, BytesAfter = p.Value.BytesAfter }, StringComparer.OrdinalIgnoreCase);
        int files = 0, replaced = 0, identical = 0; long before = 0, after = 0;
        // Si la tabla estaba al final (o aún sin desplazar), se vuelve a dejar al final al actualizarla: así la última fila, el TOTAL, siempre se ve. Si el usuario
        // la ha subido a mirar otra fila, se respeta su posición.
        bool atBottom = progressGrid.Rows.Count == 0 || progressGrid.FirstDisplayedScrollingRowIndex < 0
            || progressGrid.FirstDisplayedScrollingRowIndex + Math.Max(1, progressGrid.DisplayedRowCount(false)) >= progressGrid.Rows.Count;
        int keepFirst = progressGrid.FirstDisplayedScrollingRowIndex;
        progressGrid.SuspendLayout();
        progressGrid.Rows.Clear();
        void Add(string name, int f, int r, int i, long b, long a, bool bold)
        {
            long delta = a - b;
            var row = progressGrid.Rows[progressGrid.Rows.Add(name, f.ToString("N0"), r.ToString("N0"), i.ToString("N0"), b > 0 ? ScreenScraperDialog.FormatBytes(b) : "—", a > 0 ? ScreenScraperDialog.FormatBytes(a) : "—", BulkResultDialog.FormatDelta(delta))];
            row.Cells[6].Style.ForeColor = delta < 0 ? Color.DarkGreen : delta > 0 ? Color.DarkOrange : SystemColors.ControlText;
            if (bold) row.DefaultCellStyle.Font = new Font(Font, FontStyle.Bold);
        }
        foreach (var folder in EsDeMediaInstaller.Folders)
        {
            bool marked = folderChecks.TryGetValue(folder.Folder, out var check) && check.Checked;
            if (!copy.TryGetValue(folder.Folder, out var st)) { if (!marked) continue; st = new BulkFolderStats(); }
            Add($"{folder.Description.Replace(" (cartucho, disco)", "")} ({folder.Folder})", st.Files, st.Replaced, st.Identical, st.BytesBefore, st.BytesAfter, false);
            files += st.Files; replaced += st.Replaced; identical += st.Identical; before += st.BytesBefore; after += st.BytesAfter;
        }
        if (progressGrid.Rows.Count > 0) Add("TOTAL", files, replaced, identical, before, after, true);
        progressGrid.ClearSelection();
        progressGrid.ResumeLayout();
        try
        {
            if (progressGrid.Rows.Count > 0)
            {
                int visible = Math.Max(1, progressGrid.DisplayedRowCount(true));
                int first = atBottom ? Math.Max(0, progressGrid.Rows.Count - visible) : Math.Clamp(keepFirst, 0, progressGrid.Rows.Count - 1);
                if (first > 0 || progressGrid.FirstDisplayedScrollingRowIndex > 0) progressGrid.FirstDisplayedScrollingRowIndex = first;
            }
        }
        catch (InvalidOperationException) { /* la tabla aún no tiene alto o está oculta: no hay nada que desplazar */ }
    }

    private string SummaryText(BulkSummary s)
    {
        var parts = new List<string>
        {
            plannedWork > 0 ? $"ROMs {FinishedWork(s):N0}/{plannedWork:N0}" : $"ROMs {s.RomsDone:N0}/{s.RomsTotal:N0}",
            $"ya completas {s.AlreadyComplete:N0}"
        };
        if (s.MetadataUpdated > 0 || s.MetadataFailed > 0) parts.Add($"metadatos {s.MetadataUpdated:N0}" + (s.MetadataFailed > 0 ? $" ({s.MetadataFailed:N0} fallidos)" : ""));
        if (s.LanguagesStored > 0) parts.Add($"idiomas {s.LanguagesStored:N0}");
        FillProgressGrid(s); // guardados, sustituidos, ya estaban y espacio van por tipo de medio en la tabla de la derecha
        if (s.FoldersUnavailable > 0) parts.Add($"sin medio disponible {s.FoldersUnavailable:N0}");
        if (s.NotFound > 0) parts.Add($"no encontradas {s.NotFound:N0}");
        if (s.FoundByName > 0) parts.Add($"por nombre {s.FoundByName:N0}");
        if (s.WithErrors > 0) parts.Add($"con errores {s.WithErrors:N0}");
        if (s.SkippedSystems > 0 || s.SkippedNotFile > 0) parts.Add($"omitidas {s.SkippedNotFile:N0} (no son archivo)");
        var elapsed = clock.Elapsed;
        // El tiempo va en la barra inferior, a la derecha.
        quotaStrip.TimeText = $"tiempo {FormatSpan(elapsed)}" + (running && plannedWork > 0 ? $" · restante {RemainingText(elapsed, FinishedWork(s))}" : "");
        return string.Join(" · ", parts);
    }

    private void SetRunning(bool value, bool planning = false)
    {
        running = value && !planning;
        if (running && !iconTimer.Enabled) { digStartedAt = DateTime.Now; iconTimer.Start(); }
        else if (!running && iconTimer.Enabled) { iconTimer.Stop(); if (shovel is not null && bannerIcon is not null) bannerIcon.Image = shovel.Idle; }
        bool locked = value;
        systemsLocked = locked;
        foreach (var check in folderChecks.Values) check.Enabled = !locked;
        allMediaCheck.Enabled = !locked;
        searchNameCheck.Enabled = onlyNoMediaCheck.Enabled = replaceHeader.Enabled = !locked;
        startButton.Text = running ? "Detener" : "Scrapear";
        startButton.Enabled = !locked || running; closeButton.Enabled = !locked; UpdateExportButton();
        viewSummaryButton.Enabled = !locked && lastResult is not null;
        if (!value) UpdateDependentControls();
        else
        {
            normalizedRadio.Enabled = originalRadio.Enabled = false;
            foreach (var radios in replaceRadios.Values) radios.No.Enabled = radios.Always.Enabled = radios.Smaller.Enabled = radios.Larger.Enabled = false;
        }
    }

    // «Exportar incidencias» solo está disponible cuando hay alguna en la lista.
    // Ventana (no modal) con el registro de depuración en directo; si ya está abierta, se trae al frente.
    private void OpenDebugWindow()
    {
        if (debugWindow is { IsDisposed: false }) { debugWindow.Activate(); return; }
        debugWindow = new BulkDebugDialog(debugLog);
        debugWindow.FormClosed += (_, _) => debugWindow = null;
        debugWindow.Show(this);
    }

    // Doble clic en una incidencia: se abre el scrapeo de esa ROM sin cerrar este formulario y, al volver, se quitan las incidencias que ya no tienen sentido.
    private void OpenSingleScrape(DataGridViewRow gridRow)
    {
        if (OpenSingleHandler is null) return;
        if (running) { SetStatus("Espera a que termine la descarga para abrir el scrapeo de una ROM."); return; }
        string system = gridRow.Cells["system"].Value?.ToString() ?? "", rom = gridRow.Cells["rom"].Value?.ToString() ?? "";
        var row = roms.FirstOrDefault(r => r.System.Equals(system, StringComparison.OrdinalIgnoreCase) && r.RomName.Equals(rom, StringComparison.OrdinalIgnoreCase));
        if (row is null) return;
        trace.Add("bulk_issue_single_scrape", $"system={system}; rom={rom}");
        var (media, metadata) = OpenSingleHandler(row, this);
        CollectionChanged |= media;
        MetadataChanged |= metadata;
        Activate();
        if (!media && !metadata) return;

        // Un «medio no disponible» se da por resuelto si ya existen todos los medios que faltaban; el resto de incidencias (no encontrada, error…), si algo cambió.
        int removed = 0;
        for (int i = issuesGrid.Rows.Count - 1; i >= 0; i--)
        {
            var candidate = issuesGrid.Rows[i];
            if (!string.Equals(candidate.Cells["system"].Value?.ToString(), system, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(candidate.Cells["rom"].Value?.ToString(), rom, StringComparison.OrdinalIgnoreCase)) continue;
            bool solved = true;
            if (candidate.Cells["result"].Value?.ToString() == "Medio no disponible")
            {
                string detail = candidate.Cells["detail"].Value?.ToString() ?? "";
                var listed = EsDeMediaInstaller.Folders.Where(f => detail.Contains(f.Description, StringComparison.OrdinalIgnoreCase)).ToList();
                solved = listed.Count > 0 && listed.All(f =>
                {
                    try { return EsDeMediaInstaller.Existing(EsDeMediaInstaller.TargetBase(root, row, f.Folder)).Count > 0; }
                    catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException) { return false; }
                });
            }
            if (!solved) continue;
            issuesGrid.Rows.RemoveAt(i);
            removed++;
        }
        UpdateExportButton();
        SetStatus(removed > 0 ? $"Incidencias resueltas de {rom}: {removed}." : $"Se actualizó {rom}, pero sigue habiendo incidencias.");
    }

    private void UpdateExportButton()
    {
        int count = issuesGrid.Rows.Count;
        exportButton.Enabled = count > 0;
        issuesButton.Text = $"?  {count:N0}";
        issuesButton.Enabled = count > 0;
        if (count == 0 && issuesShown) { issuesShown = false; ApplyIssuesView(); } // sin incidencias no queda nada que mostrar
    }

    // Muestra u oculta la tabla de incidencias (con «Exportar incidencias…», que solo tiene sentido con la tabla a la vista).
    private void ApplyIssuesView()
    {
        if (issuesGroupBox is null || mainLayout is null) return;
        mainLayout.SuspendLayout();
        mainLayout.RowStyles[4].Height = issuesShown ? IssuesRowHeight : 0;
        issuesGroupBox.Visible = issuesShown;
        exportButton.Visible = issuesShown;
        issuesButton.BackColor = issuesShown ? Color.FromArgb(255, 236, 179) : SystemColors.Control;
        issuesButton.UseVisualStyleBackColor = !issuesShown;
        mainLayout.ResumeLayout(true);
    }

    private void ExportIssues()
    {
        if (issuesGrid.Rows.Count == 0) { QuietMessage.Show(this, "Exportar incidencias", "No hay incidencias que exportar."); return; }
        using var dialog = new SaveFileDialog
        {
            Title = Loc.T("Exportar incidencias"), Filter = Loc.T("CSV (*.csv)|*.csv"), DefaultExt = "csv",
            FileName = $"incidencias_screenscraper_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string Quote(object? value) => "\"" + (value?.ToString() ?? "").Replace("\"", "\"\"") + "\"";
        var lines = new List<string> { "Sistema;ROM;Resultado;Detalle" };
        foreach (DataGridViewRow row in issuesGrid.Rows)
            lines.Add(string.Join(";", row.Cells.Cast<DataGridViewCell>().Select(c => Quote(c.Value))));
        try { File.WriteAllLines(dialog.FileName, lines, new UTF8Encoding(true)); SetStatus($"Incidencias exportadas a {dialog.FileName}"); }
        catch (Exception ex) { QuietMessage.Show(this, "Exportar incidencias", ex.Message); }
    }
}
