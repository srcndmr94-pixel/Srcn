namespace SniperZoom;

internal sealed class MainForm : Form
{
    private readonly ZoomController _controller;
    private readonly Label _status = new();
    private readonly Label _hint = new();
    private readonly ComboBox _zoom = new();
    private readonly ComboBox _quality = new();
    private readonly TrackBar _lensSize = new();
    private readonly Label _lensSizeValue = new();
    private readonly CheckBox _sdrToneMap = new();
    private readonly ComboBox _thermalMode = new();
    private readonly Button _toggle = new();
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 150 };
    private bool _updating;

    public static MainForm? Current { get; private set; }

    public MainForm(ZoomController controller)
    {
        _controller = controller;
        Current = this;

        // Ekran ölçeklemesinde (%125, %150...) pencerenin bozulmaması için.
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        Text = "Sniper Zoom";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(640, 590);
        MinimumSize = new Size(640, 590);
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
            Location = new Point(24, 118), Size = new Size(592, 340),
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

        panel.Controls.Add(new Label {
            Text = "GÖRÜNTÜ KALİTESİ  (F2)", Location = new Point(315, 70),
            AutoSize = true, ForeColor = Color.FromArgb(180, 194, 210),
            Font = new Font(Font, FontStyle.Bold)
        });
        _quality.DropDownStyle = ComboBoxStyle.DropDownList;
        _quality.Items.AddRange(new object[] { "Net  ·  Lanczos", "Yumuşak  ·  Bikübik", "Piksel  ·  Keskin kare" });
        _quality.Location = new Point(315, 100);
        _quality.Size = new Size(250, 36);
        _quality.BackColor = Color.FromArgb(39, 49, 63);
        _quality.ForeColor = Color.White;
        _quality.SelectedIndexChanged += (_, _) => {
            if (!_updating && _quality.SelectedIndex >= 0) _controller.SetQualityFromUi(_quality.SelectedIndex);
        };
        panel.Controls.Add(_quality);

        _toggle.Text = "BÜYÜTEÇİ BAŞLAT";
        panel.Controls.Add(new Label {
            Text = "ZOOM DAİRESİ ÇAPI (160–1000 PX)", Location = new Point(27, 153),
            AutoSize = true, ForeColor = Color.FromArgb(180, 194, 210), Font = new Font(Font, FontStyle.Bold)
        });
        _lensSize.Minimum = 160; _lensSize.Maximum = 1000; _lensSize.TickFrequency = 64;
        _lensSize.SmallChange = 16; _lensSize.LargeChange = 64;
        _lensSize.Location = new Point(27, 178); _lensSize.Size = new Size(420, 42);
        _lensSize.ValueChanged += (_, _) => {
            if (!_updating) _controller.SetLensSize(_lensSize.Value);
            _lensSizeValue.Text = $"{_lensSize.Value} px";
        };
        panel.Controls.Add(_lensSize);
        _lensSizeValue.Location = new Point(465, 183); _lensSizeValue.Size = new Size(95, 25);
        _lensSizeValue.ForeColor = Color.White; _lensSizeValue.Font = new Font(Font, FontStyle.Bold);
        panel.Controls.Add(_lensSizeValue);
        _thermalMode.DropDownStyle = ComboBoxStyle.DropDownList;
        _thermalMode.Items.AddRange(new object[] { "Ironbow · klasik", "White Hot · beyaz sıcak", "Black Hot · siyah sıcak", "Green Phosphor · yeşil", "Amber · kehribar", "Yüksek kontrast · eşik" });
        _thermalMode.Location = new Point(27, 232); _thermalMode.Size = new Size(250, 30);
        _thermalMode.BackColor = Color.FromArgb(39, 49, 63); _thermalMode.ForeColor = Color.White;
        _thermalMode.SelectedIndexChanged += (_, _) => {
            if (!_updating && _thermalMode.SelectedIndex >= 0) _controller.SetThermalMode(_thermalMode.SelectedIndex);
        };
        panel.Controls.Add(_thermalMode);
        _sdrToneMap.Text = "SDR ton eşleme (HDR parlaklık azaltma)";
        _sdrToneMap.Location = new Point(315, 235); _sdrToneMap.Size = new Size(250, 28);
        _sdrToneMap.ForeColor = Color.White; _sdrToneMap.BackColor = panel.BackColor;
        _sdrToneMap.CheckedChanged += (_, _) => { if (!_updating) _controller.SetSdrToneMap(_sdrToneMap.Checked); };
        panel.Controls.Add(_sdrToneMap);
        _toggle.Location = new Point(27, 280);
        _toggle.Size = new Size(538, 45);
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

        _hint.Location = new Point(28, 474);
        _hint.Size = new Size(585, 100);
        _hint.ForeColor = Color.FromArgb(155, 169, 186);
        _hint.Text = "KISAYOLLAR\nFare yan tuşlarından herhangi birine çift tıkla: Aç / Kapat\nTek tık: XButton1 yakınlaştırmayı azaltır · XButton2 artırır\nF9  Zoom seviyesi     F2  Görüntü kalitesi     F1  Termal görüş\nOyun FPS: PresentMon ölçümü · Yakalama FPS: büyütecin gerçek hızı.\n\nPencereyi kapatmak programdan tamamen çıkar.";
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
        _status.Text = active ? $"● AÇIK · OYUN {_controller.GameFps:0} FPS · YAKALAMA {_controller.CaptureFps:0} FPS" : "○  BÜYÜTEÇ KAPALI";
        _status.ForeColor = active ? Color.FromArgb(83, 220, 157) : Color.FromArgb(238, 170, 95);
        _toggle.Text = active ? "BÜYÜTEÇİ KAPAT" : "BÜYÜTEÇİ BAŞLAT";
        _toggle.BackColor = active ? Color.FromArgb(185, 75, 68) : Color.FromArgb(30, 158, 111);
        _zoom.SelectedIndex = Array.IndexOf(new[] { 2, 4, 6, 8 }, _controller.CurrentZoom);
        _lensSize.Value = Math.Clamp(_controller.LensSize, _lensSize.Minimum, _lensSize.Maximum);
        _lensSizeValue.Text = $"{_lensSize.Value} px";
        _thermalMode.SelectedIndex = _controller.ThermalMode;
        _sdrToneMap.Checked = _controller.SdrToneMapEnabled;
        if (_quality.SelectedIndex != _controller.QualityIndex) _quality.SelectedIndex = _controller.QualityIndex;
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