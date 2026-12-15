using OfflineInventory.Shared.Models;

namespace OfflineInventory.Client.Forms;

/// <summary>
/// Explicit rename-conflict resolution dialog for Scenario D4 (krt0905).
/// Displays BaseName, LocalName, and ServerName and lets the user choose
/// KeepServer, KeepLocal, or a Custom merged name instead of silent overwrite.
/// </summary>
public sealed class ConflictResolutionForm : Form
{
    private readonly ConflictRecord _conflict;
    private readonly TextBox _txtCustomName = new();

    public string SelectedResolution { get; private set; } = string.Empty;
    public string ChosenName { get; private set; } = string.Empty;

    public ConflictResolutionForm(ConflictRecord conflict)
    {
        _conflict = conflict;

        Text = $"Phat hien xung dot doi ten - {conflict.Sku}";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(560, 390);
        Font = new Font("Segoe UI", 9.5f);

        BuildUi();
    }

    private void BuildUi()
    {
        var banner = new Panel
        {
            Dock = DockStyle.Top,
            Height = 62,
            BackColor = Color.FromArgb(198, 40, 40),
            Padding = new Padding(16, 10, 16, 10)
        };
        banner.Controls.Add(new Label
        {
            Text = $"XUNG DOT DOI TEN MAT HANG: {_conflict.Sku}",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 11.5f, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(16, 10)
        });
        banner.Controls.Add(new Label
        {
            Text = "Hai chi nhanh da cung doi ten trong luc mat mang. He thong KHONG tu y ghi de.",
            ForeColor = Color.FromArgb(255, 235, 235),
            AutoSize = true,
            Location = new Point(16, 36)
        });

        var grpInfo = new GroupBox
        {
            Text = "So sanh 2 phien ban",
            Location = new Point(16, 74),
            Size = new Size(528, 138)
        };

        grpInfo.Controls.Add(new Label
        {
            Text = $"Ten goc truoc khi sua (v{_conflict.BaseVersion}):",
            Location = new Point(14, 26),
            AutoSize = true,
            ForeColor = Color.DimGray
        });
        grpInfo.Controls.Add(new Label
        {
            Text = string.IsNullOrWhiteSpace(_conflict.BaseName) ? "(khong ro)" : _conflict.BaseName,
            Location = new Point(220, 26),
            AutoSize = true,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Italic)
        });

        grpInfo.Controls.Add(new Label
        {
            Text = $"Ten chi nhanh nay ({_conflict.BranchId}):",
            Location = new Point(14, 60),
            AutoSize = true,
            ForeColor = Color.FromArgb(21, 101, 192),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold)
        });
        grpInfo.Controls.Add(new Label
        {
            Text = _conflict.LocalName,
            Location = new Point(220, 60),
            Size = new Size(295, 24),
            Font = new Font("Segoe UI", 10f, FontStyle.Bold),
            ForeColor = Color.FromArgb(21, 101, 192)
        });

        grpInfo.Controls.Add(new Label
        {
            Text = $"Ten tren may chu (v{_conflict.ServerVersion} - {_conflict.ServerUpdatedBy}):",
            Location = new Point(14, 96),
            AutoSize = true,
            ForeColor = Color.FromArgb(46, 125, 50),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold)
        });
        grpInfo.Controls.Add(new Label
        {
            Text = _conflict.ServerName,
            Location = new Point(220, 96),
            Size = new Size(295, 24),
            Font = new Font("Segoe UI", 10f, FontStyle.Bold),
            ForeColor = Color.FromArgb(46, 125, 50)
        });

        var btnKeepServer = new Button
        {
            Text = $"1. Giu ten MAY CHU: \"{_conflict.ServerName}\"",
            Location = new Point(16, 224),
            Size = new Size(528, 36),
            BackColor = Color.FromArgb(46, 125, 50),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(10, 0, 0, 0)
        };
        btnKeepServer.Click += (_, _) =>
        {
            SelectedResolution = ConflictResolutions.KeepServer;
            ChosenName = _conflict.ServerName;
            DialogResult = DialogResult.OK;
            Close();
        };

        var btnKeepLocal = new Button
        {
            Text = $"2. Ap dung ten CHI NHANH NAY: \"{_conflict.LocalName}\"",
            Location = new Point(16, 268),
            Size = new Size(528, 36),
            BackColor = Color.FromArgb(21, 101, 192),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(10, 0, 0, 0)
        };
        btnKeepLocal.Click += (_, _) =>
        {
            SelectedResolution = ConflictResolutions.KeepLocal;
            ChosenName = _conflict.LocalName;
            DialogResult = DialogResult.OK;
            Close();
        };

        var lblCustom = new Label
        {
            Text = "3. Hoac nhap ten hop nhat moi:",
            Location = new Point(16, 316),
            AutoSize = true
        };

        _txtCustomName.Location = new Point(16, 340);
        _txtCustomName.Size = new Size(372, 28);
        _txtCustomName.Text = _conflict.ServerName;

        var btnCustom = new Button
        {
            Text = "Ap dung ten moi",
            Location = new Point(396, 338),
            Size = new Size(148, 30),
            BackColor = Color.FromArgb(230, 81, 0),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        btnCustom.Click += (_, _) =>
        {
            string merged = _txtCustomName.Text.Trim();
            if (string.IsNullOrWhiteSpace(merged))
            {
                MessageBox.Show("Vui long nhap ten mat hang hop le.", "Thieu ten", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            SelectedResolution = ConflictResolutions.Custom;
            ChosenName = merged;
            DialogResult = DialogResult.OK;
            Close();
        };

        Controls.AddRange(new Control[]
        {
            banner, grpInfo, btnKeepServer, btnKeepLocal, lblCustom, _txtCustomName, btnCustom
        });
    }

    private void InitializeComponent()
    {

    }
}
