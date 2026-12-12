using System.Diagnostics;
using Microsoft.Win32;

namespace HotspotMeter;

public class MainForm : Form
{
    const string RunName = "HotspotMeter";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // Иконка берётся из самого .exe (задаётся через ApplicationIcon в .csproj)
    static readonly Icon AppIcon = LoadAppIcon();

    static Icon LoadAppIcon()
    {
        try { return Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application; }
        catch { return SystemIcons.Application; }
    }

    readonly TrafficMonitor _mon = new();
    readonly ListView _list = new FlickerFreeListView();
    readonly Label _status = new();
    readonly LinkLabel _npcapLink = new();
    readonly Label _totals = new();
    readonly NotifyIcon _tray = new();
    readonly System.Windows.Forms.Timer _timer = new();

    bool _allowVisible;   // false — окно ещё ни разу не показывали (запуск в трей)
    bool _exit;           // true — пользователь выбрал «Выход», закрываем по-настоящему
    bool _cleaned;

    public MainForm(bool startHidden)
    {
        _allowVisible = !startHidden;

        Text = "HotspotMeter";
        Icon = AppIcon;
        ClientSize = new Size(1010, 360);
        StartPosition = FormStartPosition.CenterScreen;

        // ── верхняя строка состояния ──
        _status.Dock = DockStyle.Top;
        _status.Height = 28;
        _status.TextAlign = ContentAlignment.MiddleLeft;
        _status.Padding = new Padding(8, 0, 0, 0);

        // Ссылка справа в строке состояния — видна только если не найден Npcap
        _npcapLink.Text = "Скачать Npcap (npcap.com)";
        _npcapLink.AutoSize = false;
        _npcapLink.Dock = DockStyle.Right;
        _npcapLink.Width = 210;
        _npcapLink.TextAlign = ContentAlignment.MiddleRight;
        _npcapLink.Visible = false;
        _npcapLink.LinkClicked += (s, e) =>
            Process.Start(new ProcessStartInfo("https://npcap.com/") { UseShellExecute = true });
        _status.Controls.Add(_npcapLink);

        // ── нижняя панель: итого за сегодня ──
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 34 };
        _totals.Dock = DockStyle.Fill;
        _totals.TextAlign = ContentAlignment.MiddleLeft;
        _totals.Padding = new Padding(8, 0, 0, 0);
        bottom.Controls.Add(_totals);
        _totals.BringToFront();

        // ── таблица устройств ──
        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.GridLines = true;
        _list.MultiSelect = false;
        _list.HideSelection = false;
        _list.Columns.Add("Устройство", 220);
        _list.Columns.Add("IP", 110);
        _list.Columns.Add("Статус", 100);
        _list.Columns.Add("Сейчас", 170);
        _list.Columns.Add("Сегодня ↓", 100, HorizontalAlignment.Right);
        _list.Columns.Add("Сегодня ↑", 100, HorizontalAlignment.Right);
        _list.Columns.Add("За месяц", 100, HorizontalAlignment.Right);
        _list.Columns.Add("Всего", 100, HorizontalAlignment.Right);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Переименовать...", null, (s, e) => RenameSelected());
        menu.Items.Add("Удалить из списка", null, (s, e) => ForgetSelected());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Сбросить всю статистику...", null, (s, e) => ResetAll());
        _list.ContextMenuStrip = menu;
        _list.DoubleClick += (s, e) => RenameSelected();

        // ── вкладки: «Трафик» и «Настройки» ──
        var trafficPage = new TabPage("Трафик");
        trafficPage.Controls.Add(_list);
        trafficPage.Controls.Add(bottom);
        trafficPage.Controls.Add(_status);
        _list.BringToFront();   // Fill-элемент должен быть «сверху» по порядку, чтобы занять остаток места

        var settings = new SettingsPage(IsAutostart, SetAutostart) { Dock = DockStyle.Fill };
        var settingsPage = new TabPage("Настройки");
        settingsPage.Controls.Add(settings);

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(trafficPage);
        tabs.TabPages.Add(settingsPage);
        Controls.Add(tabs);

        // ── иконка в трее ──
        _tray.Icon = AppIcon;
        _tray.Text = "HotspotMeter";
        _tray.Visible = true;
        _tray.DoubleClick += (s, e) => ShowWindow();
        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Открыть", null, (s, e) => ShowWindow());
        trayMenu.Items.Add("Выход", null, (s, e) => ExitApp());
        _tray.ContextMenuStrip = trayMenu;

        // ── запуск счётчика и таймера обновления ──
        _mon.Start();
        _timer.Interval = 1000;
        _timer.Tick += (s, e) => Tick();
        _timer.Start();

        _ = Handle;   // создаём окно заранее, чтобы оно корректно закрывалось, даже если ни разу не показывалось

        // Автовключение хот-спота (если стоит галочка) — после старта цикла сообщений
        BeginInvoke(new Action(() => _ = settings.AutoStartHotspotAsync()));
    }

    // Запуск «в трей»: окно не показывается, пока пользователь сам не откроет его
    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(_allowVisible && value);

    // Крестик прячет окно в трей, а не закрывает программу
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    // Сюда попадаем и при выключении Windows — сохраняем данные
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Cleanup();
        base.OnFormClosed(e);
    }

    void ShowWindow()
    {
        _allowVisible = true;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    void ExitApp()
    {
        _exit = true;
        Cleanup();
        Application.Exit();
    }

    void Cleanup()
    {
        if (_cleaned) return;
        _cleaned = true;
        _timer.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        _mon.Dispose();   // останавливает перехват и сохраняет статистику
    }

    // ───────────────────────── обновление раз в секунду ─────────────────────────

    void Tick()
    {
        var rows = _mon.Snapshot();   // вызывать надо всегда: заодно считается скорость и меняется день

        long dayDown = rows.Sum(r => r.TodayDown);
        long dayUp = rows.Sum(r => r.TodayUp);

        string tip = $"Сегодня: ↓ {Fmt(dayDown)}  ↑ {Fmt(dayUp)}";
        _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;

        if (!Visible || WindowState == FormWindowState.Minimized) return;   // окно скрыто — таблицу не трогаем

        _status.Text = _mon.Status;
        _npcapLink.Visible = _mon.NpcapMissing;
        _totals.Text = $"Сегодня всего: ↓ {Fmt(dayDown)}   ↑ {Fmt(dayUp)}      " +
                       "(↓ — скачали устройства, ↑ — отправили; двойной клик по устройству — задать имя)";
        UpdateList(rows);
    }

    void UpdateList(List<Row> rows)
    {
        string? selected = _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Name : null;

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var r in rows)
        {
            bool online = (DateTime.Now - r.LastSeen).TotalSeconds < 60;
            string state = online ? "онлайн"
                         : r.LastSeen.Year > 2000 ? "был " + r.LastSeen.ToString("dd.MM HH:mm")
                         : "—";
            string speed = online ? $"↓ {Fmt(r.SpeedDown)}/с   ↑ {Fmt(r.SpeedUp)}/с" : "";

            var item = new ListViewItem(new string[]
            {
                r.Name != "" ? r.Name : r.Mac,
                r.Ip, state, speed,
                Fmt(r.TodayDown), Fmt(r.TodayUp), Fmt(r.Month), Fmt(r.Total)
            });
            item.Name = r.Mac;
            _list.Items.Add(item);
            if (r.Mac == selected) item.Selected = true;
        }
        _list.EndUpdate();
    }

    // ───────────────────────── действия с устройствами ─────────────────────────

    void RenameSelected()
    {
        if (_list.SelectedItems.Count == 0) return;
        string mac = _list.SelectedItems[0].Name;
        var name = Prompt("Имя устройства", $"Как назвать устройство {mac}?", _mon.GetName(mac));
        if (name != null) _mon.Rename(mac, name);
    }

    void ForgetSelected()
    {
        if (_list.SelectedItems.Count == 0) return;
        string mac = _list.SelectedItems[0].Name;
        if (MessageBox.Show(this, "Удалить устройство и всю его статистику?", "Подтверждение",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            _mon.Forget(mac);
    }

    void ResetAll()
    {
        if (MessageBox.Show(this, "Обнулить статистику всех устройств? Имена сохранятся.", "Подтверждение",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            _mon.ResetAll();
    }

    string? Prompt(string title, string label, string initial)
    {
        using var f = new Form
        {
            Text = title,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(340, 110),
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false
        };
        var lbl = new Label { Text = label, Left = 12, Top = 12, Width = 316 };
        var box = new TextBox { Text = initial, Left = 12, Top = 36, Width = 316 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 172, Top = 70, Width = 75 };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Left = 253, Top = 70, Width = 75 };
        f.Controls.AddRange(new Control[] { lbl, box, ok, cancel });
        f.AcceptButton = ok;
        f.CancelButton = cancel;
        return f.ShowDialog(this) == DialogResult.OK ? box.Text.Trim() : null;
    }

    // ───────────────────────── автозапуск и форматирование ─────────────────────────

    static bool IsAutostart()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunName) != null;
    }

    static void SetAutostart(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" --tray");
        else key.DeleteValue(RunName, false);
    }

    static string Fmt(double bytes)
    {
        string[] units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{v:0} Б" : $"{v:0.##} {units[i]}";
    }
}

/// <summary>ListView без мерцания при обновлении каждую секунду.</summary>
class FlickerFreeListView : ListView
{
    public FlickerFreeListView() { DoubleBuffered = true; }
}
