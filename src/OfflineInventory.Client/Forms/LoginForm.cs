using System.Text.Json;

namespace OfflineInventory.Client.Forms;

public sealed class LoginConfig
{
    public string ServerHost { get; set; } = "127.0.0.1";
    public int ServerPort { get; set; } = 5050;
    public string BranchId { get; set; } = "CN-A";
}

public sealed class LoginForm : Form
{
    private readonly TextBox _txtHost = new();
    private readonly NumericUpDown _numPort = new();
    private readonly TextBox _txtBranch = new();
    private readonly Button _btnLogin = new();
    private readonly Button _btnCancel = new();

    private static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "Data", "last_login.json");

    public LoginConfig ResultConfig { get; private set; } = new();

    public LoginForm()
    {
        Text = "Dang nhap Chi nhanh - Kho hang ngoai tuyen";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(430, 265);
        Font = new Font("Segoe UI", 9.5f);

        LoadSavedConfig();
        BuildUi();
    }

    private void LoadSavedConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<LoginConfig>(json);
                if (cfg != null) ResultConfig = cfg;
            }
        }
        catch
        {
            // Ignore malformed config
        }
    }

    private void SaveConfig(LoginConfig cfg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Non-critical
        }
    }

    private void BuildUi()
    {
        var lblTitle = new Label
        {
            Text = "KHO HANG NGOAI TUYEN (DE A - LTMCB)",
            Font = new Font("Segoe UI", 12f, FontStyle.Bold),
            ForeColor = Color.FromArgb(20, 60, 120),
            AutoSize = true,
            Location = new Point(22, 18)
        };

        var lblSub = new Label
        {
            Text = "Nhap thong tin may chu TCP va ma chi nhanh de bat dau.",
            ForeColor = Color.DimGray,
            AutoSize = true,
            Location = new Point(22, 46)
        };

        var lblHost = new Label { Text = "IP / Host may chu:", Location = new Point(24, 84), AutoSize = true };
        _txtHost.Location = new Point(165, 80);
        _txtHost.Width = 235;
        _txtHost.Text = ResultConfig.ServerHost;

        var lblPort = new Label { Text = "Cong TCP:", Location = new Point(24, 120), AutoSize = true };
        _numPort.Location = new Point(165, 116);
        _numPort.Width = 110;
        _numPort.Minimum = 1;
        _numPort.Maximum = 65535;
        _numPort.Value = Math.Clamp(ResultConfig.ServerPort, 1, 65535);

        var lblBranch = new Label { Text = "Ma chi nhanh:", Location = new Point(24, 156), AutoSize = true };
        _txtBranch.Location = new Point(165, 152);
        _txtBranch.Width = 235;
        _txtBranch.Text = ResultConfig.BranchId;

        var lblHint = new Label
        {
            Text = "VD: CN-A, CN-B, CN-C. Moi chi nhanh co file SQLite rieng tren dia.",
            ForeColor = Color.Gray,
            Font = new Font("Segoe UI", 8.5f),
            AutoSize = true,
            Location = new Point(24, 186)
        };

        _btnLogin.Text = "Dang nhap";
        _btnLogin.BackColor = Color.FromArgb(25, 118, 210);
        _btnLogin.ForeColor = Color.White;
        _btnLogin.FlatStyle = FlatStyle.Flat;
        _btnLogin.Size = new Size(120, 34);
        _btnLogin.Location = new Point(165, 216);
        _btnLogin.Click += OnLoginClick;

        _btnCancel.Text = "Thoat";
        _btnCancel.Size = new Size(100, 34);
        _btnCancel.Location = new Point(300, 216);
        _btnCancel.DialogResult = DialogResult.Cancel;

        AcceptButton = _btnLogin;
        CancelButton = _btnCancel;

        Controls.AddRange(new Control[]
        {
            lblTitle, lblSub, lblHost, _txtHost, lblPort, _numPort,
            lblBranch, _txtBranch, lblHint, _btnLogin, _btnCancel
        });
    }

    private void OnLoginClick(object? sender, EventArgs e)
    {
        string host = _txtHost.Text.Trim();
        string branch = _txtBranch.Text.Trim();

        if (string.IsNullOrWhiteSpace(host))
        {
            MessageBox.Show("Vui long nhap dia chi IP hoac Host cua may chu.", "Thieu thong tin", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _txtHost.Focus();
            return;
        }

        if (string.IsNullOrWhiteSpace(branch))
        {
            MessageBox.Show("Vui long nhap ma chi nhanh (VD: CN-A).", "Thieu thong tin", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _txtBranch.Focus();
            return;
        }

        ResultConfig = new LoginConfig
        {
            ServerHost = host,
            ServerPort = (int)_numPort.Value,
            BranchId = branch
        };

        SaveConfig(ResultConfig);
        DialogResult = DialogResult.OK;
        Close();
    }
}
