namespace SniperZoom;

internal sealed class MainForm : Form
{
    private readonly ZoomController _controller;
    private readonly Label _status = new();
    private readonly Label _hint = new();
    private readonly ComboBox _zoom = new();
    private readonly Button _toggle = new();
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 150 };
    private bool _updating;

    public static MainForm? Current { get; private set; }

    public MainForm(ZoomController controller)
    {
        _controller = controller;
        Current = this;

        Text = "Sniper Zoom";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(640, 470);
        MinimumSize = new Size(640, 470);
        BackColor = Color.FromArgb(15, 19, 26);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 10F);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;

        var header = new Panel { Dock = DockStyle.Top, Height = 96, BackColor = Color.FromArgb(23, 30, 40) };
        header.Controls.Add(new Label {
            Text = "SNIPER ZOOM", Font = new Font("Segoe UI", 23F, FontStyle.Bold),
            ForeColor = Color.White, AutoSize = true, Location = new Point(25, 13)
        });
        header.Controls.Add(new Label {
            Text = "YÜKSEK KALİTELİ ÖLÇEKLEME · TERMAL GÖRÜŞ", ForeColor = Color.FromArgb(145, 160, 178),
            AutoSize = true, Location = new Point(29, 58)
        });
        Controls.Add(header);

        var panel = new Panel {
            Location = new Point(24, 118), Size = new Size(592, 220),
            BackColor = Color.FromArgb(25, 33, 44)
        };
        Controls.Add(panel);

        _status.Location = new Point(25, 20);
        _status.Size = new Size(540, 34);
        _status.Font = new Font("Segoe UI", 15F, FontStyle.Bold);
        panel.Controls.Add(_status);

        panel.Controls.Add(new Label {
            Text = "YAKINLAŞTIRMA SEVİYESİ", Location = new Point(27, 70),
            AutoSize = true, ForeColor = Color.FromArgb(180, 194, 210),
            Font = new Font(Font, FontStyle.Bold)
        });

        _zoom.DropDownStyle = ComboBoxStyle.DropDownList;
        _zoom.Items.AddRange(new object[] { "2x  ·  Hafif", "4x  ·  Orta", "6x  ·  Güçlü", "8x  ·  Maksimum" });
        _zoom.Location = new Point(27, 100);
        _zoom.Size = new Size(250, 36);
        _zoom.BackColor = Color.FromArgb(39, 49, 63);
        _zoom.ForeColor = Color.White;
        _zoom.SelectedIndexChanged += (_, _) => {
            if (!_updating && _zoom.SelectedIndex >= 0)
                _controller.SetZoom(new[] { 2, 4, 6, 8 }[_zoom.SelectedIndex]);
            RefreshStatus();
        };
        panel.Controls.Add(_zoom);

        _toggle.Text = "BÜYÜTEÇİ BAŞLAT";
        _toggle.Location = new Point(27, 155);
        _toggle.Size = new Size(538, 48);
        _toggle.FlatStyle = FlatStyle.Flat;
        _toggle.FlatAppearance.BorderSize = 0;
        _toggle.BackColor = Color.FromArgb(30, 158, 111);
        _toggle.ForeColor = Color.White;
        _toggle.Font = new Font("Segoe UI", 12F, FontStyle.Bold);
        _toggle.Cursor = Cursors.Hand;
        _toggle.Click += (_, _) => {
            _controller.ToggleFromUi();
            RefreshStatus();
            if (_controller.IsEnabled)
            {
                // The settings window must not remain foreground and steal game input.
                Hide();
            }
        };
        panel.Controls.Add(_toggle);

        _hint.Location = new Point(28, 357);
        _hint.Size = new Size(585, 90);
        _hint.ForeColor = Color.FromArgb(155, 169, 186);
        _hint.Text = "KISAYOLLAR\nF8  Aç / Kapat       F9  Zoom seviyesini değiştir       F1  Termal görüş\nFare yan tuşları  XButton1: azalt  ·  XButton2: artır\nFPS değeri büyütecin yakalama hızıdır; oyunun gerçek FPS değeri değildir.\nTermal görünüm sahte renk filtresidir; gerçek ısı ölçümü yapmaz.\nPencereyi kapatmak programdan tamamen çıkar.";
        Controls.Add(_hint);

        _uiTimer.Tick += (_, _) => RefreshStatus();
        _uiTimer.Start();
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
        if (IsDisposed) return;
        _updating = true;
        var active = _controller.IsEnabled;
        _status.Text = active ? $"●  BÜYÜTEÇ AÇIK  ·  { _controller.CaptureFps:0} FPS YAKALAMA" : "○  BÜYÜTEÇ KAPALI";
        _status.ForeColor = active ? Color.FromArgb(83, 220, 157) : Color.FromArgb(238, 170, 95);
        _toggle.Text = active ? "BÜYÜTEÇİ KAPAT" : "BÜYÜTEÇİ BAŞLAT";
        _toggle.BackColor = active ? Color.FromArgb(185, 75, 68) : Color.FromArgb(30, 158, 111);
        _zoom.SelectedIndex = Array.IndexOf(new[] { 2, 4, 6, 8 }, _controller.CurrentZoom);
        _updating = false;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _uiTimer.Stop();
        _uiTimer.Dispose();
        Current = null;
        base.OnFormClosed(e);
        Application.Exit();
    }
}