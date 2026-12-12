using System.Text;
using System.Text.Json;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace HotspotMeter;

/// <summary>Свои настройки программы (рядом с data.json): сейчас только «включать хот-спот при запуске».</summary>
public class AppSettings
{
    public bool StartHotspot { get; set; }

    static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HotspotMeter", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch { /* битый файл — берём настройки по умолчанию */ }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch { }
    }
}

/// <summary>Управление «Мобильным хот-спотом» Windows (то же, что в Параметры → Сеть → Мобильный хот-спот).</summary>
public sealed class HotspotController
{
    // Сначала пробуем «главное» интернет-подключение, потом все Wi-Fi профили:
    // при включённом WARP главным может оказаться его виртуальный адаптер, а раздавать с него Windows не умеет.
    static IEnumerable<ConnectionProfile> Candidates()
    {
        var inet = NetworkInformation.GetInternetConnectionProfile();
        if (inet != null) yield return inet;
        foreach (var p in NetworkInformation.GetConnectionProfiles())
            if (p.IsWlanConnectionProfile) yield return p;
    }

    static NetworkOperatorTetheringManager GetManager()
    {
        string reason = "нет подключения к интернету";
        foreach (var p in Candidates())
        {
            var cap = NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(p);
            if (cap == TetheringCapability.Enabled)
                return NetworkOperatorTetheringManager.CreateFromConnectionProfile(p);
            reason = cap.ToString();
        }
        throw new InvalidOperationException("Windows не может раздавать интернет: " + reason);
    }

    public bool IsOn() => GetManager().TetheringOperationalState == TetheringOperationalState.On;

    /// <summary>Текущие настройки точки из Windows. Band: 0 — любая, 1 — 2,4 ГГц, 2 — 5 ГГц.</summary>
    public (string Ssid, string Pass, int Band) ReadConfig()
    {
        var c = GetManager().GetCurrentAccessPointConfiguration();
        int band = c.Band switch
        {
            TetheringWiFiBand.TwoPointFourGigahertz => 1,
            TetheringWiFiBand.FiveGigahertz => 2,
            _ => 0
        };
        return (c.Ssid, c.Passphrase, band);
    }

    /// <summary>Включает/выключает хот-спот. Возвращает текст ошибки или null, если всё получилось.</summary>
    public async Task<string?> SetEnabledAsync(bool on)
    {
        var mgr = GetManager();
        var state = mgr.TetheringOperationalState;
        if (on && state == TetheringOperationalState.On) return null;
        if (!on && state == TetheringOperationalState.Off) return null;

        var r = on ? await mgr.StartTetheringAsync() : await mgr.StopTetheringAsync();
        return r.Status == TetheringOperationStatus.Success ? null : Describe(r);
    }

    /// <summary>Меняет имя, пароль и частоту. Если хот-спот был включён — перезапускает его.</summary>
    public async Task<string?> ApplyAsync(string ssid, string pass, int band)
    {
        var mgr = GetManager();
        bool wasOn = mgr.TetheringOperationalState == TetheringOperationalState.On;
        if (wasOn)
        {
            var stop = await mgr.StopTetheringAsync();
            if (stop.Status != TetheringOperationStatus.Success) return Describe(stop);
        }

        var cfg = new NetworkOperatorTetheringAccessPointConfiguration
        {
            Ssid = ssid,
            Passphrase = pass,
            Band = band == 1 ? TetheringWiFiBand.TwoPointFourGigahertz
                 : band == 2 ? TetheringWiFiBand.FiveGigahertz
                 : TetheringWiFiBand.Auto
        };
        await mgr.ConfigureAccessPointAsync(cfg);

        if (wasOn)
        {
            var start = await mgr.StartTetheringAsync();
            if (start.Status != TetheringOperationStatus.Success)
                return "Настройки сохранены, но хот-спот не включился: " + Describe(start);
        }
        return null;
    }

    static string Describe(NetworkOperatorTetheringOperationResult r)
    {
        string text = r.Status switch
        {
            TetheringOperationStatus.WiFiDeviceOff => "Wi-Fi на ноутбуке выключен",
            TetheringOperationStatus.OperationInProgress => "Windows ещё выполняет прошлую операцию, повторите через пару секунд",
            TetheringOperationStatus.NetworkLimitedConnectivity => "нет нормального подключения к интернету",
            TetheringOperationStatus.MobileBroadbandDeviceOff => "мобильный модем выключен",
            _ => r.Status.ToString()
        };
        return string.IsNullOrEmpty(r.AdditionalErrorMessage) ? text : $"{text} ({r.AdditionalErrorMessage})";
    }
}

/// <summary>Вкладка «Настройки»: хот-спот Windows + две галочки автозапуска.</summary>
public class SettingsPage : Panel
{
    readonly HotspotController _hs = new();
    readonly AppSettings _cfg = AppSettings.Load();
    readonly Func<bool> _getAppAutostart;
    readonly Action<bool> _setAppAutostart;

    readonly Label _state = new();
    readonly Button _toggle = new();
    readonly TextBox _ssid = new();
    readonly TextBox _pass = new();
    readonly ComboBox _band = new();
    readonly Button _apply = new();
    readonly CheckBox _autoHotspot = new();
    readonly CheckBox _autoApp = new();
    readonly Label _msg = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 3000 };

    bool _busy;          // идёт операция с хот-спотом
    bool _touched;       // пользователь сам нажимал кнопки — автовключение больше не вмешивается
    bool _configLoaded;  // поля имени/пароля/частоты уже заполнены из Windows

    public SettingsPage(Func<bool> getAppAutostart, Action<bool> setAppAutostart)
    {
        _getAppAutostart = getAppAutostart;
        _setAppAutostart = setAppAutostart;

        var t = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            Padding = new Padding(16),
            AutoScroll = true
        };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        Controls.Add(t);

        int row = 0;
        void AddRow(string label, Control c)
        {
            var l = new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(4, 8, 16, 8) };
            c.Margin = new Padding(4, 6, 4, 6);
            t.Controls.Add(l, 0, row);
            t.Controls.Add(c, 1, row);
            row++;
        }
        void AddWide(Control c)
        {
            c.Margin = new Padding(4, 8, 4, 8);
            t.Controls.Add(c, 0, row);
            t.SetColumnSpan(c, 2);
            row++;
        }

        // ── состояние хот-спота и кнопка вкл/выкл ──
        _state.AutoSize = true;
        _state.Text = "…";
        _state.Font = new Font(Font, FontStyle.Bold);
        _state.Margin = new Padding(0, 7, 16, 0);
        _toggle.Text = "Включить";
        _toggle.AutoSize = true;
        _toggle.MinimumSize = new Size(110, 30);
        var statePanel = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        statePanel.Controls.Add(_state);
        statePanel.Controls.Add(_toggle);
        AddRow("Хот-спот:", statePanel);

        // ── имя, пароль, частота ──
        _ssid.Width = 260;
        _pass.Width = 260;
        _band.Width = 260;
        _band.DropDownStyle = ComboBoxStyle.DropDownList;
        _band.Items.AddRange(new object[] { "Любая (выбирает Windows)", "2,4 ГГц", "5 ГГц" });
        _band.SelectedIndex = 0;
        AddRow("Имя сети (SSID):", _ssid);
        AddRow("Пароль (8–63 символа):", _pass);
        AddRow("Частота:", _band);

        var hint = new Label
        {
            Text = "Пока ноутбук сам подключён к Wi-Fi общежития, Windows обычно ставит хот-споту ту же частоту, что у этого Wi-Fi.",
            AutoSize = true,
            MaximumSize = new Size(520, 0),
            ForeColor = SystemColors.GrayText
        };
        AddWide(hint);

        _apply.Text = "Применить";
        _apply.AutoSize = true;
        _apply.MinimumSize = new Size(110, 30);
        AddRow("", _apply);

        // ── две галочки автозапуска ──
        _autoHotspot.Text = "Включать хот-спот при запуске HotspotMeter";
        _autoHotspot.AutoSize = true;
        _autoHotspot.Checked = _cfg.StartHotspot;
        _autoHotspot.CheckedChanged += (s, e) => { _cfg.StartHotspot = _autoHotspot.Checked; _cfg.Save(); };
        AddWide(_autoHotspot);

        _autoApp.Text = "Запускать HotspotMeter вместе с Windows";
        _autoApp.AutoSize = true;
        _autoApp.Checked = _getAppAutostart();
        _autoApp.CheckedChanged += (s, e) => _setAppAutostart(_autoApp.Checked);
        AddWide(_autoApp);

        // ── строка с результатом последнего действия ──
        _msg.AutoSize = true;
        _msg.MaximumSize = new Size(560, 0);
        AddWide(_msg);

        // ── события ──
        _toggle.Click += async (s, e) =>
        {
            _touched = true;
            await Run(async () => await _hs.SetEnabledAsync(!_hs.IsOn()));
        };
        _apply.Click += async (s, e) =>
        {
            _touched = true;
            await ApplyClicked();
        };

        // Состояние хот-спота обновляем раз в 3 секунды, пока вкладка открыта
        _timer.Tick += (s, e) =>
        {
            if (!Visible || _busy) return;
            if (!_configLoaded) LoadConfig();
            RefreshState();
        };
        _timer.Start();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && !_busy)
        {
            if (!_configLoaded) LoadConfig();
            RefreshState();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }

    // ───────────────────────── действия ─────────────────────────

    void LoadConfig()
    {
        try
        {
            var (ssid, pass, band) = _hs.ReadConfig();
            _ssid.Text = ssid;
            _pass.Text = pass;
            _band.SelectedIndex = band;
            _configLoaded = true;
        }
        catch (Exception ex)
        {
            _msg.Text = "Не удалось прочитать настройки хот-спота: " + ex.Message;
        }
    }

    public void RefreshState()
    {
        try
        {
            bool on = _hs.IsOn();
            _state.Text = on ? "включён" : "выключен";
            _state.ForeColor = on ? Color.ForestGreen : SystemColors.GrayText;
            _toggle.Text = on ? "Выключить" : "Включить";
        }
        catch
        {
            _state.Text = "недоступен";
            _state.ForeColor = Color.Firebrick;
            _toggle.Text = "Включить";
        }
    }

    /// <summary>Выполняет операцию с хот-спотом: блокирует кнопки, показывает результат.</summary>
    async Task Run(Func<Task<string?>> action)
    {
        if (_busy) return;
        _busy = true;
        _toggle.Enabled = _apply.Enabled = false;
        _msg.Text = "Подождите...";
        try
        {
            string? error = await action();
            _msg.Text = error ?? "Готово.";
            if (error == null && !_configLoaded) LoadConfig();
        }
        catch (Exception ex)
        {
            _msg.Text = "Ошибка: " + ex.Message;
        }
        finally
        {
            _busy = false;
            _toggle.Enabled = _apply.Enabled = true;
            RefreshState();
        }
    }

    async Task ApplyClicked()
    {
        string ssid = _ssid.Text.Trim();
        string pass = _pass.Text;
        if (ssid.Length == 0 || Encoding.UTF8.GetByteCount(ssid) > 32)
        {
            _msg.Text = "Имя сети должно быть от 1 до 32 байт (русские буквы занимают по 2 байта).";
            return;
        }
        if (pass.Length < 8 || pass.Length > 63)
        {
            _msg.Text = "Пароль должен быть от 8 до 63 символов.";
            return;
        }

        bool on = false;
        try { on = _hs.IsOn(); } catch { }
        if (on && MessageBox.Show(this,
                "Хот-спот будет перезапущен, устройства на несколько секунд отключатся. Продолжить?",
                "HotspotMeter", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        int band = _band.SelectedIndex;
        await Run(() => _hs.ApplyAsync(ssid, pass, band));
    }

    /// <summary>Автовключение при запуске программы. Wi-Fi может подняться не сразу после входа в Windows,
    /// поэтому пробуем несколько раз (примерно две минуты) и сдаёмся, если пользователь сам тронул кнопки.</summary>
    public async Task AutoStartHotspotAsync()
    {
        if (!_cfg.StartHotspot) return;

        string last = "";
        for (int i = 0; i < 24 && !_touched && !IsDisposed; i++)
        {
            try
            {
                if (_hs.IsOn()) { RefreshState(); return; }
                var err = await _hs.SetEnabledAsync(true);
                if (err == null)
                {
                    if (!_configLoaded) LoadConfig();
                    RefreshState();
                    _msg.Text = "Хот-спот включён автоматически.";
                    return;
                }
                last = err;
            }
            catch (Exception ex) { last = ex.Message; }

            await Task.Delay(5000);
        }

        if (!_touched && !IsDisposed)
            _msg.Text = "Не удалось включить хот-спот автоматически: " + last;
    }
}
