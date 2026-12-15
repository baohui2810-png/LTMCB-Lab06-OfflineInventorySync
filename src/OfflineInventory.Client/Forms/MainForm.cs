using System.Reflection;
using OfflineInventory.Client.Database;
using OfflineInventory.Client.Network;
using OfflineInventory.Shared.Models;

namespace OfflineInventory.Client.Forms;

public sealed class MainForm : Form
{
    private readonly LoginConfig _config;
    private readonly ClientDatabase _db;
    private readonly SyncEngine _syncEngine;

    private readonly Panel _statusBanner = new();
    private readonly Label _lblConnState = new();
    private readonly Label _lblBranchInfo = new();
    private readonly Label _lblCounters = new();

    private readonly DataGridView _gridProducts = new();
    private readonly DataGridView _gridPending = new();
    private readonly DataGridView _gridTransactions = new();
    private readonly DataGridView _gridConflicts = new();
    private readonly TextBox _txtLog = new();

    private readonly Label _lblSelectedSku = new();
    private readonly Label _lblSelectedSummary = new();
    private readonly NumericUpDown _numSellQty = new();
    private readonly NumericUpDown _numImportQty = new();
    private readonly NumericUpDown _numTargetQty = new();
    private readonly TextBox _txtNewName = new();
    private readonly NumericUpDown _numBatchCount = new();
    private readonly TextBox _txtTxFilterSku = new();
    private readonly Label _lblTxCount = new();

    private readonly Queue<ConflictRecord> _conflictDialogQueue = new();
    private bool _isShowingConflictDialog;
    private List<ProductDisplayRow> _currentRows = new();
    private string? _selectedSku;

    public MainForm(LoginConfig config)
    {
        _config = config;
        _db = new ClientDatabase(config.BranchId);
        _syncEngine = new SyncEngine(config.ServerHost, config.ServerPort, _db);

        Text = $"Kho Hang Ngoai Tuyen - Chi nhanh [{config.BranchId}]";
        WindowState = FormWindowState.Normal;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1200, 760);
        MinimumSize = new Size(1020, 660);
        Font = new Font("Segoe UI", 9.5f);

        BuildUi();
        WireEvents();
        RefreshAllViews();

        _syncEngine.Start();
    }

    private void BuildUi()
    {
        // 1. Top Status Banner (very clear visual Online / Syncing / Offline indicator for D1 & D2)
        _statusBanner.Dock = DockStyle.Top;
        _statusBanner.Height = 64;
        _statusBanner.BackColor = Color.FromArgb(183, 28, 28);
        _statusBanner.Padding = new Padding(16, 8, 16, 8);

        _lblConnState.Text = "● DANG KET NOI...";
        _lblConnState.ForeColor = Color.White;
        _lblConnState.Font = new Font("Segoe UI", 13f, FontStyle.Bold);
        _lblConnState.AutoSize = true;
        _lblConnState.Location = new Point(16, 8);

        _lblBranchInfo.Text = $"Chi nhanh: {_config.BranchId} | May chu: {_config.ServerHost}:{_config.ServerPort} | DB cuc bo: {_db.DbPath}";
        _lblBranchInfo.ForeColor = Color.FromArgb(240, 240, 240);
        _lblBranchInfo.Font = new Font("Segoe UI", 8.8f);
        _lblBranchInfo.AutoSize = true;
        _lblBranchInfo.Location = new Point(16, 36);

        _lblCounters.Text = "Hang cho: 0 phieu | ServerSeq: 0";
        _lblCounters.ForeColor = Color.White;
        _lblCounters.Font = new Font("Segoe UI", 10.5f, FontStyle.Bold);
        _lblCounters.AutoSize = true;
        _lblCounters.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _lblCounters.Location = new Point(880, 18);

        _statusBanner.Controls.AddRange(new Control[] { _lblConnState, _lblBranchInfo, _lblCounters });

        // 2. Bottom Activity Log
        var logPanel = new Panel { Dock = DockStyle.Bottom, Height = 125, Padding = new Padding(8, 4, 8, 8) };
        var lblLogTitle = new Label { Text = "Nhat ky dong bo & mang (Realtime):", Dock = DockStyle.Top, Height = 20, ForeColor = Color.DimGray };
        _txtLog.Dock = DockStyle.Fill;
        _txtLog.Multiline = true;
        _txtLog.ReadOnly = true;
        _txtLog.ScrollBars = ScrollBars.Vertical;
        _txtLog.Font = new Font("Consolas", 8.8f);
        _txtLog.BackColor = Color.FromArgb(24, 26, 30);
        _txtLog.ForeColor = Color.FromArgb(220, 235, 220);
        logPanel.Controls.Add(_txtLog);
        logPanel.Controls.Add(lblLogTitle);

        // 3. Main TabControl
        var tabs = new TabControl { Dock = DockStyle.Fill };

        // Tab 1: Inventory & Operations
        var tabInventory = new TabPage("Kho hang & Giao dich");
        BuildInventoryTab(tabInventory);

        // Tab 2: Persistent Offline Outbox
        var tabPending = new TabPage("Hang cho ngoai tuyen (Outbox)");
        BuildPendingTab(tabPending);

        // Tab 3: Transaction History
        var tabTx = new TabPage("Lich su phieu (Doi chieu CSDL)");
        BuildTransactionsTab(tabTx);

        // Tab 4: Conflict Audit Log
        var tabConflicts = new TabPage("Lich su xung dot (D4)");
        BuildConflictsTab(tabConflicts);

        tabs.TabPages.AddRange(new[] { tabInventory, tabPending, tabTx, tabConflicts });

        Controls.Add(tabs);
        Controls.Add(logPanel);
        Controls.Add(_statusBanner);
    }

    private void BuildInventoryTab(TabPage page)
    {
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            SplitterDistance = 760,
            FixedPanel = FixedPanel.Panel2
        };

        // Left: Products Grid
        ConfigureGrid(_gridProducts);
        _gridProducts.Dock = DockStyle.Fill;
        _gridProducts.Columns.AddRange(new DataGridViewColumn[]
        {
            new DataGridViewTextBoxColumn { Name = "Sku", HeaderText = "SKU", Width = 85 },
            new DataGridViewTextBoxColumn { Name = "DisplayedName", HeaderText = "Ten mat hang", Width = 230 },
            new DataGridViewTextBoxColumn { Name = "DisplayedQuantity", HeaderText = "Ton hien tai", Width = 95 },
            new DataGridViewTextBoxColumn { Name = "PendingDelta", HeaderText = "Cho gui", Width = 75 },
            new DataGridViewTextBoxColumn { Name = "ServerQuantity", HeaderText = "Ton may chu", Width = 95 },
            new DataGridViewTextBoxColumn { Name = "NameVersion", HeaderText = "Ver ten", Width = 65 },
            new DataGridViewTextBoxColumn { Name = "UpdatedBy", HeaderText = "Cap nhat boi", Width = 105 }
        });
        _gridProducts.SelectionChanged += (_, _) => UpdateSelectedProductPanel();
        split.Panel1.Controls.Add(_gridProducts);

        // Right: Action Panel
        var actionPanel = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = new Padding(10),
            BackColor = Color.FromArgb(247, 249, 252)
        };

        int y = 8;

        _lblSelectedSku.Text = "Chon 1 mat hang ben trai";
        _lblSelectedSku.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
        _lblSelectedSku.ForeColor = Color.FromArgb(20, 60, 120);
        _lblSelectedSku.Location = new Point(10, y);
        _lblSelectedSku.AutoSize = true;
        y += 26;

        _lblSelectedSummary.Text = "";
        _lblSelectedSummary.ForeColor = Color.DimGray;
        _lblSelectedSummary.Location = new Point(10, y);
        _lblSelectedSummary.Size = new Size(340, 22);
        y += 30;

        // Group 1: Sell / Import (Delta operations - D3)
        var grpStock = new GroupBox { Text = "Ban hang / Nhap hang (Phieu Delta)", Location = new Point(10, y), Size = new Size(345, 118) };
        grpStock.Controls.Add(new Label { Text = "So luong ban:", Location = new Point(12, 30), AutoSize = true });
        _numSellQty.Location = new Point(112, 26);
        _numSellQty.Width = 75;
        _numSellQty.Minimum = 1;
        _numSellQty.Maximum = 100000;
        _numSellQty.Value = 1;

        var btnSell = new Button
        {
            Text = "Ban hang (-)",
            Location = new Point(198, 24),
            Size = new Size(134, 30),
            BackColor = Color.FromArgb(211, 47, 47),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        btnSell.Click += (_, _) => OnStockMove(OperationTypes.StockOut, -(int)_numSellQty.Value, "Ban hang tai chi nhanh");

        grpStock.Controls.Add(new Label { Text = "So luong nhap:", Location = new Point(12, 74), AutoSize = true });
        _numImportQty.Location = new Point(112, 70);
        _numImportQty.Width = 75;
        _numImportQty.Minimum = 1;
        _numImportQty.Maximum = 100000;
        _numImportQty.Value = 10;

        var btnImport = new Button
        {
            Text = "Nhap hang (+)",
            Location = new Point(198, 68),
            Size = new Size(134, 30),
            BackColor = Color.FromArgb(46, 125, 50),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        btnImport.Click += (_, _) => OnStockMove(OperationTypes.StockIn, (int)_numImportQty.Value, "Nhap hang tai chi nhanh");

        grpStock.Controls.AddRange(new Control[] { _numSellQty, btnSell, _numImportQty, btnImport });
        y += 126;

        // Group 2: Set target stock directly (D1: e.g. 50 -> 45, still creates a Delta -5 op!)
        var grpAdjust = new GroupBox { Text = "Sua ton kho nhanh (Tu dong tinh Delta)", Location = new Point(10, y), Size = new Size(345, 72) };
        grpAdjust.Controls.Add(new Label { Text = "Ton moi:", Location = new Point(12, 32), AutoSize = true });
        _numTargetQty.Location = new Point(112, 28);
        _numTargetQty.Width = 75;
        _numTargetQty.Minimum = -100000;
        _numTargetQty.Maximum = 1000000;

        var btnAdjust = new Button
        {
            Text = "Cap nhat ton",
            Location = new Point(198, 26),
            Size = new Size(134, 30),
            BackColor = Color.FromArgb(25, 118, 210),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        btnAdjust.Click += (_, _) => OnAdjustStockToTarget();
        grpAdjust.Controls.AddRange(new Control[] { _numTargetQty, btnAdjust });
        y += 80;

        // Group 3: Rename Product (D4 - Optimistic Concurrency + Conflict Detection)
        var grpRename = new GroupBox { Text = "Doi ten mat hang (Kiem tra xung dot D4)", Location = new Point(10, y), Size = new Size(345, 96) };
        _txtNewName.Location = new Point(12, 26);
        _txtNewName.Width = 320;
        var btnRename = new Button
        {
            Text = "Luu ten moi",
            Location = new Point(198, 56),
            Size = new Size(134, 30),
            BackColor = Color.FromArgb(106, 27, 154),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        btnRename.Click += (_, _) => OnRenameProduct();
        grpRename.Controls.AddRange(new Control[] { _txtNewName, btnRename });
        y += 104;

        // Group 4: Batch Ticket Creator (Helper for D5: 20 tickets, D7: 5 tickets)
        var grpBatch = new GroupBox { Text = "Tao hang loat phieu xuat (Ho tro demo D5 / D7)", Location = new Point(10, y), Size = new Size(345, 102) };
        grpBatch.Controls.Add(new Label { Text = "So phieu (1 cai/phieu):", Location = new Point(12, 28), AutoSize = true });
        _numBatchCount.Location = new Point(155, 24);
        _numBatchCount.Width = 65;
        _numBatchCount.Minimum = 1;
        _numBatchCount.Maximum = 500;
        _numBatchCount.Value = 20;

        var btnBatchCreate = new Button
        {
            Text = "Tao phieu",
            Location = new Point(228, 22),
            Size = new Size(104, 28),
            BackColor = Color.FromArgb(230, 81, 0),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        btnBatchCreate.Click += (_, _) => OnCreateBatchExport((int)_numBatchCount.Value);

        var btnQuick5 = new Button { Text = "Nhanh: 5 phieu (D7)", Location = new Point(12, 60), Size = new Size(155, 28) };
        btnQuick5.Click += (_, _) => OnCreateBatchExport(5);

        var btnQuick20 = new Button { Text = "Nhanh: 20 phieu (D5)", Location = new Point(177, 60), Size = new Size(155, 28) };
        btnQuick20.Click += (_, _) => OnCreateBatchExport(20);

        grpBatch.Controls.AddRange(new Control[] { _numBatchCount, btnBatchCreate, btnQuick5, btnQuick20 });
        y += 110;

        // Add new product button
        var btnAddProduct = new Button
        {
            Text = "+ Them mat hang moi",
            Location = new Point(10, y),
            Size = new Size(345, 34),
            BackColor = Color.FromArgb(55, 71, 79),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        btnAddProduct.Click += (_, _) => OnCreateNewProduct();

        actionPanel.Controls.AddRange(new Control[]
        {
            _lblSelectedSku, _lblSelectedSummary, grpStock, grpAdjust, grpRename, grpBatch, btnAddProduct
        });

        split.Panel2.Controls.Add(actionPanel);
        page.Controls.Add(split);
    }

    private void BuildPendingTab(TabPage page)
    {
        var topInfo = new Panel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(8, 8, 8, 4) };
        topInfo.Controls.Add(new Label
        {
            Text = $"Hang cho duoc luu ben vung tren dia SQLite (WAL + FULL): {_db.DbPath}",
            AutoSize = true,
            ForeColor = Color.FromArgb(20, 60, 120),
            Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        });

        ConfigureGrid(_gridPending);
        _gridPending.Dock = DockStyle.Fill;
        _gridPending.Columns.AddRange(new DataGridViewColumn[]
        {
            new DataGridViewTextBoxColumn { Name = "LocalSeq", HeaderText = "#", Width = 55 },
            new DataGridViewTextBoxColumn { Name = "OpId", HeaderText = "OpId (Chong trung)", Width = 230 },
            new DataGridViewTextBoxColumn { Name = "OpType", HeaderText = "Loai lenh", Width = 130 },
            new DataGridViewTextBoxColumn { Name = "Sku", HeaderText = "SKU", Width = 90 },
            new DataGridViewTextBoxColumn { Name = "Detail", HeaderText = "Noi dung (Delta / Ten moi)", Width = 230 },
            new DataGridViewTextBoxColumn { Name = "State", HeaderText = "Trang thai", Width = 100 },
            new DataGridViewTextBoxColumn { Name = "CreatedAt", HeaderText = "Thoi gian tao", Width = 175 }
        });

        page.Controls.Add(_gridPending);
        page.Controls.Add(topInfo);
    }

    private void BuildTransactionsTab(TabPage page)
    {
        var filterBar = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(8, 8, 8, 4) };
        var lblFilter = new Label { Text = "Loc theo SKU / Chi nhanh:", Location = new Point(8, 10), AutoSize = true };
        _txtTxFilterSku.Location = new Point(170, 7);
        _txtTxFilterSku.Width = 180;
        _txtTxFilterSku.TextChanged += (_, _) => RefreshTransactionsGrid();

        _lblTxCount.Location = new Point(370, 10);
        _lblTxCount.AutoSize = true;
        _lblTxCount.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        _lblTxCount.ForeColor = Color.FromArgb(20, 60, 120);

        filterBar.Controls.AddRange(new Control[] { lblFilter, _txtTxFilterSku, _lblTxCount });

        ConfigureGrid(_gridTransactions);
        _gridTransactions.Dock = DockStyle.Fill;
        _gridTransactions.Columns.AddRange(new DataGridViewColumn[]
        {
            new DataGridViewTextBoxColumn { Name = "ServerSeq", HeaderText = "Seq", Width = 65 },
            new DataGridViewTextBoxColumn { Name = "OpId", HeaderText = "OpId", Width = 225 },
            new DataGridViewTextBoxColumn { Name = "Sku", HeaderText = "SKU", Width = 90 },
            new DataGridViewTextBoxColumn { Name = "BranchId", HeaderText = "Chi nhanh", Width = 100 },
            new DataGridViewTextBoxColumn { Name = "OpType", HeaderText = "Loai phieu", Width = 120 },
            new DataGridViewTextBoxColumn { Name = "QuantityDelta", HeaderText = "Delta", Width = 75 },
            new DataGridViewTextBoxColumn { Name = "Note", HeaderText = "Ghi chu", Width = 220 },
            new DataGridViewTextBoxColumn { Name = "CommittedAt", HeaderText = "Gio ghi may chu", Width = 170 }
        });

        page.Controls.Add(_gridTransactions);
        page.Controls.Add(filterBar);
    }

    private void BuildConflictsTab(TabPage page)
    {
        var topBar = new Panel { Dock = DockStyle.Top, Height = 42, Padding = new Padding(8, 6, 8, 6) };
        var btnResolveSelected = new Button
        {
            Text = "Xu ly xung dot dang chon",
            Location = new Point(8, 6),
            Size = new Size(200, 30),
            BackColor = Color.FromArgb(198, 40, 40),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        btnResolveSelected.Click += (_, _) => OnResolveSelectedConflict();
        topBar.Controls.Add(btnResolveSelected);

        ConfigureGrid(_gridConflicts);
        _gridConflicts.Dock = DockStyle.Fill;
        _gridConflicts.Columns.AddRange(new DataGridViewColumn[]
        {
            new DataGridViewTextBoxColumn { Name = "Status", HeaderText = "Trang thai", Width = 165 },
            new DataGridViewTextBoxColumn { Name = "Sku", HeaderText = "SKU", Width = 85 },
            new DataGridViewTextBoxColumn { Name = "BranchId", HeaderText = "Chi nhanh", Width = 95 },
            new DataGridViewTextBoxColumn { Name = "BaseName", HeaderText = "Ten goc", Width = 140 },
            new DataGridViewTextBoxColumn { Name = "LocalName", HeaderText = "Ten cuc bo", Width = 170 },
            new DataGridViewTextBoxColumn { Name = "ServerName", HeaderText = "Ten may chu", Width = 175 },
            new DataGridViewTextBoxColumn { Name = "ResolvedName", HeaderText = "Ket qua chon", Width = 170 },
            new DataGridViewTextBoxColumn { Name = "CreatedAt", HeaderText = "Thoi gian", Width = 155 }
        });
        _gridConflicts.CellDoubleClick += (_, _) => OnResolveSelectedConflict();

        page.Controls.Add(_gridConflicts);
        page.Controls.Add(topBar);
    }

    private static void ConfigureGrid(DataGridView grid)
    {
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.ReadOnly = true;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.MultiSelect = false;
        grid.RowHeadersVisible = false;
        grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
        grid.BackgroundColor = Color.White;
        grid.BorderStyle = BorderStyle.FixedSingle;
        grid.EnableHeadersVisualStyles = false;
        grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(236, 240, 246);
        grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 9.2f, FontStyle.Bold);
        grid.ColumnHeadersHeight = 32;
        grid.RowTemplate.Height = 28;

        // Enable double buffering for smooth realtime updates
        typeof(DataGridView)
            .GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(grid, true, null);
    }

    private void WireEvents()
    {
        _syncEngine.ConnectionStateChanged += (state, detail) => RunOnUi(() => UpdateBanner(state, detail));
        _syncEngine.DataChanged += () => RunOnUi(RefreshAllViews);
        _syncEngine.LogMessage += msg => RunOnUi(() => AppendLog(msg));
        _syncEngine.ConflictDetected += conflict => RunOnUi(() =>
        {
            _conflictDialogQueue.Enqueue(conflict);
            _ = ProcessConflictQueueAsync();
        });

        FormClosing += async (_, _) =>
        {
            await _syncEngine.DisposeAsync();
        };
    }

    private void UpdateBanner(ConnectionState state, string detail)
    {
        switch (state)
        {
            case ConnectionState.Online:
                _statusBanner.BackColor = Color.FromArgb(46, 125, 50);
                _lblConnState.Text = $"● TRUC TUYEN (Online) - {detail}";
                break;
            case ConnectionState.Syncing:
                _statusBanner.BackColor = Color.FromArgb(230, 81, 0);
                _lblConnState.Text = $"◐ DANG DONG BO - {detail}";
                break;
            case ConnectionState.Connecting:
                _statusBanner.BackColor = Color.FromArgb(69, 90, 100);
                _lblConnState.Text = $"◌ DANG KET NOI - {detail}";
                break;
            default:
                _statusBanner.BackColor = Color.FromArgb(198, 40, 40);
                _lblConnState.Text = $"● NGOAI TUYEN (Offline) - {detail}";
                break;
        }

        UpdateCountersLabel();
    }

    private void UpdateCountersLabel()
    {
        int pending = _db.GetPendingCount();
        long seq = _db.GetLastServerSeq();
        _lblCounters.Text = $"Hang cho: {pending} phieu | ServerSeq: #{seq}";
        _lblCounters.Left = Math.Max(420, _statusBanner.ClientSize.Width - _lblCounters.Width - 20);
    }

    private void RefreshAllViews()
    {
        RefreshProductsGrid();
        RefreshPendingGrid();
        RefreshTransactionsGrid();
        RefreshConflictsGrid();
        UpdateCountersLabel();
    }

    private void RefreshProductsGrid()
    {
        string? keepSku = _selectedSku;
        _currentRows = _db.GetProductDisplayRows();

        _gridProducts.Rows.Clear();
        int selectIndex = -1;

        for (int i = 0; i < _currentRows.Count; i++)
        {
            var r = _currentRows[i];
            int idx = _gridProducts.Rows.Add(
                r.Sku,
                r.DisplayedName,
                r.DisplayedQuantity,
                r.PendingDelta == 0 ? "" : (r.PendingDelta > 0 ? $"+{r.PendingDelta}" : r.PendingDelta.ToString()),
                r.ServerQuantity,
                $"v{r.NameVersion}",
                r.UpdatedBy);

            if (r.PendingDelta != 0 || r.HasPendingRename)
            {
                _gridProducts.Rows[idx].DefaultCellStyle.BackColor = Color.FromArgb(255, 248, 225);
            }

            if (string.Equals(r.Sku, keepSku, StringComparison.OrdinalIgnoreCase))
            {
                selectIndex = idx;
            }
        }

        if (_gridProducts.Rows.Count > 0)
        {
            int targetIdx = selectIndex >= 0 ? selectIndex : 0;
            _gridProducts.ClearSelection();
            _gridProducts.Rows[targetIdx].Selected = true;
            _selectedSku = _currentRows[targetIdx].Sku;
        }

        UpdateSelectedProductPanel();
    }

    private void RefreshPendingGrid()
    {
        var pending = _db.GetPendingOperations();
        _gridPending.Rows.Clear();
        foreach (var op in pending)
        {
            string detail = op.OpType == OperationTypes.RenameProduct
                ? $"Doi ten: '{op.OldName}' -> '{op.NewName}' (Base v{op.BaseNameVersion})"
                : $"Delta: {(op.QuantityDelta >= 0 ? "+" : "")}{op.QuantityDelta} | {op.Note}";

            int idx = _gridPending.Rows.Add(
                op.LocalSeq,
                op.OpId,
                op.OpType,
                op.Sku,
                detail,
                op.State,
                FormatLocalTime(op.CreatedAt));

            if (op.State == PendingStates.Conflict)
            {
                _gridPending.Rows[idx].DefaultCellStyle.BackColor = Color.FromArgb(255, 235, 238);
            }
        }
    }

    private void RefreshTransactionsGrid()
    {
        var all = _db.GetTransactionHistory();
        string filter = _txtTxFilterSku.Text.Trim();
        var filtered = string.IsNullOrEmpty(filter)
            ? all
            : all.Where(t =>
                t.Sku.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                t.BranchId.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                t.OpType.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        _gridTransactions.Rows.Clear();
        foreach (var t in filtered)
        {
            _gridTransactions.Rows.Add(
                t.ServerSeq,
                t.OpId,
                t.Sku,
                t.BranchId,
                t.OpType,
                t.QuantityDelta > 0 ? $"+{t.QuantityDelta}" : t.QuantityDelta.ToString(),
                t.Note,
                FormatLocalTime(t.ServerCommittedAt));
        }

        int totalDelta = filtered.Sum(x => x.QuantityDelta);
        _lblTxCount.Text = $"Hien thi: {filtered.Count} phieu (Tong trong DB: {all.Count} phieu | Tong Delta: {(totalDelta >= 0 ? "+" : "")}{totalDelta})";
    }

    private void RefreshConflictsGrid()
    {
        var conflicts = _db.GetConflicts();
        _gridConflicts.Rows.Clear();
        foreach (var c in conflicts)
        {
            int idx = _gridConflicts.Rows.Add(
                c.Status,
                c.Sku,
                c.BranchId,
                c.BaseName,
                c.LocalName,
                $"{c.ServerName} ({c.ServerUpdatedBy})",
                c.ResolvedName,
                FormatLocalTime(c.CreatedAt));
            _gridConflicts.Rows[idx].Tag = c;

            if (c.Status == ConflictStatuses.Pending)
            {
                _gridConflicts.Rows[idx].DefaultCellStyle.BackColor = Color.FromArgb(255, 235, 238);
            }
        }
    }

    private ProductDisplayRow? GetSelectedProduct()
    {
        if (_gridProducts.SelectedRows.Count == 0) return null;
        string? sku = _gridProducts.SelectedRows[0].Cells["Sku"].Value?.ToString();
        if (string.IsNullOrEmpty(sku)) return null;
        _selectedSku = sku;
        return _currentRows.FirstOrDefault(r => string.Equals(r.Sku, sku, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateSelectedProductPanel()
    {
        var prod = GetSelectedProduct();
        if (prod == null)
        {
            _lblSelectedSku.Text = "Chua chon mat hang";
            _lblSelectedSummary.Text = "Hay doi tai du lieu hoac them mat hang moi.";
            return;
        }

        _lblSelectedSku.Text = $"{prod.Sku} - {prod.DisplayedName}";
        _lblSelectedSummary.Text = $"Ton hien tai: {prod.DisplayedQuantity} (May chu: {prod.ServerQuantity}, Cho gui: {prod.PendingDelta}) | Ver ten: v{prod.NameVersion}";
        _numTargetQty.Value = Math.Clamp(prod.DisplayedQuantity, (int)_numTargetQty.Minimum, (int)_numTargetQty.Maximum);
        _txtNewName.Text = prod.ServerName;
    }

    private void OnStockMove(string opType, int delta, string note)
    {
        var prod = GetSelectedProduct();
        if (prod == null)
        {
            MessageBox.Show("Vui long chon 1 mat hang trong danh sach.", "Chua chon mat hang", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var op = _db.EnqueueOperation(prod.Sku, opType, delta, note: note);
        AppendLog($"[LOCAL] Ghi hang cho {op.OpType} {op.Sku} Delta={delta} (OpId={op.OpId[..8]}...)");
        RefreshAllViews();
        _syncEngine.TriggerSync();
    }

    private void OnAdjustStockToTarget()
    {
        var prod = GetSelectedProduct();
        if (prod == null) return;

        int targetQty = (int)_numTargetQty.Value;
        int delta = targetQty - prod.DisplayedQuantity;
        if (delta == 0)
        {
            MessageBox.Show("So ton moi trung voi ton hien tai.", "Khong co thay doi", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string opType = delta < 0 ? OperationTypes.StockOut : OperationTypes.StockAdjust;
        var op = _db.EnqueueOperation(prod.Sku, opType, delta, note: $"Dieu chinh ton {prod.DisplayedQuantity} -> {targetQty}");
        AppendLog($"[LOCAL] Ghi phieu dieu chinh {prod.Sku} Delta={delta} (OpId={op.OpId[..8]}...)");
        RefreshAllViews();
        _syncEngine.TriggerSync();
    }

    private void OnRenameProduct()
    {
        var prod = GetSelectedProduct();
        if (prod == null) return;

        string newName = _txtNewName.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            MessageBox.Show("Ten mat hang khong duoc de trong.", "Loi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (string.Equals(newName, prod.ServerName, StringComparison.Ordinal) && !prod.HasPendingRename)
        {
            MessageBox.Show("Ten moi giong ten hien tai.", "Khong co thay doi", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var op = _db.EnqueueOperation(
            sku: prod.Sku,
            opType: OperationTypes.RenameProduct,
            quantityDelta: 0,
            newName: newName,
            oldName: prod.ServerName,
            baseNameVersion: prod.NameVersion,
            note: $"Doi ten tu '{prod.ServerName}' -> '{newName}'");

        AppendLog($"[LOCAL] Ghi lenh doi ten {prod.Sku} -> '{newName}' (BaseVer=v{prod.NameVersion}, OpId={op.OpId[..8]}...)");
        RefreshAllViews();
        _syncEngine.TriggerSync();
    }

    private void OnCreateBatchExport(int count)
    {
        var prod = GetSelectedProduct();
        if (prod == null)
        {
            MessageBox.Show("Vui long chon 1 mat hang truoc khi tao hang loat phieu.", "Chua chon mat hang", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        for (int i = 1; i <= count; i++)
        {
            _db.EnqueueOperation(
                sku: prod.Sku,
                opType: OperationTypes.StockOut,
                quantityDelta: -1,
                note: $"Phieu xuat lo #{i}/{count}");
        }

        AppendLog($"[LOCAL] Da tao va luu ben vung {count} phieu xuat (moi phieu -1) cho {prod.Sku} xuong SQLite tren dia.");
        RefreshAllViews();
        _syncEngine.TriggerSync();
    }

    private void OnCreateNewProduct()
    {
        using var dlg = new CreateProductForm();
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        _db.EnqueueOperation(
            sku: dlg.Sku,
            opType: OperationTypes.CreateProduct,
            quantityDelta: dlg.InitialQuantity,
            newName: dlg.NewProductName,
            note: "Tao mat hang moi");

        AppendLog($"[LOCAL] Them mat hang moi {dlg.Sku} - '{dlg.NewProductName}' (Ton={dlg.InitialQuantity}).");
        RefreshAllViews();
        _syncEngine.TriggerSync();
    }

    private void OnResolveSelectedConflict()
    {
        if (_gridConflicts.SelectedRows.Count == 0) return;
        if (_gridConflicts.SelectedRows[0].Tag is not ConflictRecord conflict) return;

        if (conflict.Status != ConflictStatuses.Pending)
        {
            MessageBox.Show($"Xung dot nay da duoc xu ly ({conflict.Status} -> '{conflict.ResolvedName}').", "Da xu ly", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _conflictDialogQueue.Enqueue(conflict);
        _ = ProcessConflictQueueAsync();
    }

    private async Task ProcessConflictQueueAsync()
    {
        if (_isShowingConflictDialog) return;
        _isShowingConflictDialog = true;

        try
        {
            while (_conflictDialogQueue.Count > 0)
            {
                var conflict = _conflictDialogQueue.Dequeue();

                // Re-fetch latest conflict record from local DB
                var latest = _db.GetConflicts().FirstOrDefault(c => c.ConflictId == conflict.ConflictId) ?? conflict;
                if (latest.Status != ConflictStatuses.Pending) continue;

                using var dlg = new ConflictResolutionForm(latest);
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    try
                    {
                        var ack = await _syncEngine.ResolveConflictAsync(latest, dlg.SelectedResolution, dlg.ChosenName);
                        if (!ack.Success)
                        {
                            MessageBox.Show(ack.Message, "Chua the xu ly xung dot", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            if (ack.VersionChangedAgain && ack.UpdatedConflict != null)
                            {
                                _conflictDialogQueue.Enqueue(ack.UpdatedConflict);
                            }
                        }
                        else
                        {
                            MessageBox.Show(ack.Message, "Da xu ly xung dot", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        }
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show($"Loi gui lua chon giai quyet xung dot: {ex.Message}", "Loi mang", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
                else
                {
                    AppendLog($"[XUNG DOT] Nguoi dung dong hop thoai. Xung dot {latest.Sku} van duoc giu trang thai PENDING trong tab 'Lich su xung dot'.");
                }
            }
        }
        finally
        {
            _isShowingConflictDialog = false;
            RefreshAllViews();
        }
    }

    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
        if (_txtLog.TextLength > 25000)
        {
            _txtLog.Text = _txtLog.Text[^10000..];
        }
        _txtLog.AppendText(line);
    }

    private static string FormatLocalTime(string isoUtc)
    {
        if (DateTimeOffset.TryParse(isoUtc, out var dto))
        {
            return dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        }
        return isoUtc;
    }

    private void RunOnUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(action); } catch { }
        }
        else
        {
            action();
        }
    }
}
