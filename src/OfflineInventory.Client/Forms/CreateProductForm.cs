namespace OfflineInventory.Client.Forms;

public sealed class CreateProductForm : Form
{
    private readonly TextBox _txtSku = new();
    private readonly TextBox _txtName = new();
    private readonly NumericUpDown _numQty = new();

    public string Sku => _txtSku.Text.Trim().ToUpperInvariant();
    public string NewProductName => _txtName.Text.Trim();
    public int InitialQuantity => (int)_numQty.Value;

    public CreateProductForm()
    {
        Text = "Them mat hang moi";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(380, 210);
        Font = new Font("Segoe UI", 9.5f);

        var lblSku = new Label { Text = "Ma SKU (VD: SKU-200):", Location = new Point(20, 24), AutoSize = true };
        _txtSku.Location = new Point(165, 20);
        _txtSku.Width = 190;

        var lblName = new Label { Text = "Ten mat hang:", Location = new Point(20, 64), AutoSize = true };
        _txtName.Location = new Point(165, 60);
        _txtName.Width = 190;

        var lblQty = new Label { Text = "Ton kho ban dau:", Location = new Point(20, 104), AutoSize = true };
        _numQty.Location = new Point(165, 100);
        _numQty.Width = 120;
        _numQty.Minimum = 0;
        _numQty.Maximum = 1000000;
        _numQty.Value = 10;

        var btnOk = new Button
        {
            Text = "Tao mat hang",
            Location = new Point(165, 152),
            Size = new Size(110, 32),
            BackColor = Color.FromArgb(46, 125, 50),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        btnOk.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_txtSku.Text) || string.IsNullOrWhiteSpace(_txtName.Text))
            {
                MessageBox.Show("Vui long nhap day du Ma SKU va Ten mat hang.", "Thieu thong tin", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        };

        var btnCancel = new Button
        {
            Text = "Huy",
            Location = new Point(283, 152),
            Size = new Size(72, 32),
            DialogResult = DialogResult.Cancel
        };

        AcceptButton = btnOk;
        CancelButton = btnCancel;
        Controls.AddRange(new Control[] { lblSku, _txtSku, lblName, _txtName, lblQty, _numQty, btnOk, btnCancel });
    }
}
