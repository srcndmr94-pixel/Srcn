namespace SniperZoom;

internal sealed class MainForm : Form
{
    private readonly ZoomController _controller;
    private readonly Label _status = new();
    private readonly ComboBox _zoom = new();
    public static MainForm? Current { get; private set; }

    public MainForm(ZoomController controller)
    {
        _controller = controller;
        Current = this;
        Text = "SNIPER ZOOM";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(620, 440);
        MinimumSize = new Size(620, 440);
        BackColor = Color.FromArgb(18, 22, 29);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 10F);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;

        var header = new Panel { Dock = DockStyle.Top, Height = 86, BackColor = Color.FromArgb(25, 32, 42) };
        header.Controls.Add(new Label { Text = "SNIPER ZOOM", Font = new Font("Segoe UI", 21F, FontStyle.Bold), ForeColor = Color.White, AutoSize = true, Location = new Point(24, 12) });
        header.Controls.Add(new Label { Text = "OYUN DIŞI EKRAN BÜYÜTECİ", ForeColor = Color.FromArgb(145, 160, 178), AutoSize = true, Location = new Point(27, 51) });
        Controls.Add(header);

        var panel = new Panel { Location = new Point(24, 110), Size = new Size(572, 190), BackColor = Color.FromArgb(27, 34, 44) };
        Controls.Add(panel);
        panel.Controls.Add(new Label { Text = "BÜYÜTME SEVİYESİ", Location = new Point(22, 20), AutoSize = true, ForeColor = Color.FromArgb(180, 194, 210), Font = new Font(Font, FontStyle.Bold) });
        _zoom.DropDownStyle = ComboBoxStyle.DropDownList;
        _zoom.Items.AddRange(new object[] { "2x  ·  Hafif", "4x  ·  Orta", "6x  ·  Güçlü", "8x  ·  Maksimum" });
        _zoom.SelectedIndex = 0;
        _zoom.Location = new Point(24, 54);
        _zoom.Size = new Size(230, 36);
        _zoom.BackColor = Color.FromArgb(39, 49, 63);
        _zoom.ForeColor = Color.White;
        _zoom.SelectedIndexChanged += (_, _) => _controller.SetZoom(new[] { 2, 4, 6, 8 }[_zoom.SelectedIndex]);
        panel.Controls.Add(_zoom);

        var start = new Button { Text = "BÜYÜTEÇİ BAŞLAT  ·  F8", Location = new Point(24, 112), Size = new Size(250, 48), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(43, 151, 111), ForeColor = Color.White, Font = new Font(Font, FontStyle.Bold), Cursor = Cursors.Hand };
        start.FlatAppearance.BorderSize = 0;
        start.Click += (_, _) => { _controller.ToggleFromUi(); RefreshStatus(); };
        panel.Controls.Add(start);

        var next = new Button { Text = "ZOOM DEĞİŞTİR  ·  F9", Location = new Point(292, 112), Size = new Size(250, 48), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(55, 75, 100), ForeColor = Color.White, Font = new Font(Font, FontStyle.Bold), Cursor = Cursors.Hand };
        next.FlatAppearance.BorderSize = 0;
        next.Click += (_, _) => { _controller.CycleFromUi(); RefreshStatus(); };
        panel.Controls.Add(next);

        _status.Location = new Point(28, 318);
        _status.Size = new Size(560, 30);
        _status.Font = new Font("Segoe UI", 12F, FontStyle.Bold);
        _status.ForeColor = Color.FromArgb(93, 210, 160);
        Controls.Add(_status);

        Controls.Add(new Label { Text = "FARE: XButton1 küçült  |  XButton2 büyüt\nF8: Aç / Kapat     F9: Yakınlaştırma seviyesini değiştir\nProgram oyun dosyalarına müdahale etmez. En iyi uyumluluk: Kenarlıksız pencere modu.", Location = new Point(28, 354), Size = new Size(560, 68), ForeColor = Color.FromArgb(150, 164, 180) });
        RefreshStatus();
    }

    public void ShowFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void RefreshStatus()
    {
        _status.Text = (_controller.IsEnabled ? "● BÜYÜTEÇ AKTİF" : "○ BÜYÜTEÇ KAPALI") + "     |     " + _controller.CurrentZoom + "x";
        _zoom.SelectedIndex = Array.IndexOf(new[] { 2, 4, 6, 8 }, _controller.CurrentZoom);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Current = null;
        base.OnFormClosed(e);
        Application.Exit();
    }
}