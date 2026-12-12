using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using SharpPcap;

namespace HotspotMeter;

/// <summary>Одно устройство, подключённое к хот-споту. Ключ — MAC-адрес.</summary>
public class Device
{
    public string Mac { get; set; } = "";
    public string Name { get; set; } = "";
    public string Ip { get; set; } = "";
    public DateTime LastSeen { get; set; }

    /// <summary>"гггг-мм-дд" → [скачало устройство, отправило устройство], в байтах.</summary>
    public Dictionary<string, long[]> Days { get; set; } = new();

    // Поля ниже в файл не сохраняются (System.Text.Json пишет только свойства)
    public long[] Today = new long[2];
    public uint IpRaw;
    public long PrevDown, PrevUp;
}

/// <summary>Строка таблицы для окна.</summary>
public record Row(string Mac, string Name, string Ip, DateTime LastSeen,
                  long TodayDown, long TodayUp, long Month, long Total,
                  double SpeedDown, double SpeedUp);

record Hotspot(NetworkInterface Nic, uint Ip, uint Mask);

/// <summary>
/// Слушает адаптер хот-спота (там, где ещё нет ни NAT, ни WARP) и считает байты по MAC-адресу устройства.
/// Учитывается только "обычный" интернет-трафик: мультикаст, броадкаст и общение с самим ноутбуком отбрасываются.
/// </summary>
public sealed class TrafficMonitor : IDisposable
{
    readonly object _lock = new();
    readonly Dictionary<ulong, Device> _devices = new();
    readonly string _file;
    readonly ManualResetEvent _stopEvent = new(false);
    readonly Stopwatch _sw = Stopwatch.StartNew();

    Thread? _thread;
    System.Threading.Timer? _saveTimer;
    bool _disposed;

    string _dayKey = TodayKey();
    long _lastSnapMs;
    uint _net, _mask, _gw;   // подсеть хот-спота и адрес ноутбука в ней (обычно 192.168.137.1)

    public string Status { get; private set; } = "Запуск...";
    public bool NpcapMissing { get; private set; }   // true — не найден Npcap (wpcap.dll)

    public TrafficMonitor()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HotspotMeter");
        Directory.CreateDirectory(dir);
        _file = Path.Combine(dir, "data.json");
        Load();
    }

    // ───────────────────────── запуск / остановка ─────────────────────────

    public void Start()
    {
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "HotspotCapture" };
        _thread.Start();
        _saveTimer = new System.Threading.Timer(_ => Save(), null, 30_000, 30_000);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopEvent.Set();
        _saveTimer?.Dispose();
        _thread?.Join(3000);
        Save();
    }

    // ───────────────────────── перехват пакетов ─────────────────────────

    void CaptureLoop()
    {
        while (!_stopEvent.WaitOne(0))
        {
            ILiveDevice? dev = null;
            try
            {
                var hs = FindHotspot();
                if (hs == null)
                {
                    Status = "Хот-спот выключен — жду включения...";
                    _stopEvent.WaitOne(3000);
                    continue;
                }

                // Свежий список адаптеров: хот-спот мог появиться уже после запуска программы
                dev = CaptureDeviceList.New()
                    .FirstOrDefault(d => d.Name.Contains(hs.Nic.Id, StringComparison.OrdinalIgnoreCase));
                if (dev == null)
                {
                    Status = "Npcap не видит адаптер хот-спота: " + hs.Nic.Name;
                    _stopEvent.WaitOne(5000);
                    continue;
                }

                _mask = hs.Mask;
                _net = hs.Ip & hs.Mask;
                _gw = hs.Ip;

                dev.OnPacketArrival += OnPacket;
                // Без promiscuous-режима: на Wi-Fi-адаптерах он часто не включается, а нам он не нужен —
                // весь трафик клиентов всё равно идёт через ноутбук
                dev.Open(new DeviceConfiguration { Mode = DeviceModes.None, ReadTimeout = 500 });
                try { dev.Filter = "ip and not ether multicast"; } catch { /* не критично, ниже фильтруем сами */ }
                dev.StartCapture();
                NpcapMissing = false;
                Status = $"Считаю трафик: {hs.Nic.Name} ({IpToString(hs.Ip)})";

                // Следим, что хот-спот не выключили и не перезапустили
                while (!_stopEvent.WaitOne(3000))
                {
                    var cur = FindHotspot();
                    if (cur == null || cur.Nic.Id != hs.Nic.Id || cur.Ip != hs.Ip || !dev.Started) break;
                }
            }
            catch (Exception ex)
            {
                NpcapMissing = ex is DllNotFoundException || ex.InnerException is DllNotFoundException;
                Status = NpcapMissing
                    ? "Не найден Npcap (wpcap.dll) — установите Npcap"
                    : "Ошибка: " + ex.Message;
                _stopEvent.WaitOne(5000);
            }
            finally
            {
                if (dev != null)
                {
                    dev.OnPacketArrival -= OnPacket;
                    try { dev.StopCapture(); } catch { }
                    try { dev.Close(); } catch { }
                }
            }
        }
    }

    /// <summary>Ищет адаптер хот-спота: подсеть 192.168.137.x (её всегда выдаёт общий доступ Windows)
    /// либо виртуальный адаптер Wi-Fi Direct / «Подключение по локальной сети* N».</summary>
    static Hotspot? FindHotspot()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;

                IPAddress? ip = null, mask = null;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    ip = ua.Address;
                    mask = ua.IPv4Mask;
                    break;
                }
                if (ip == null || mask == null) continue;

                var s = ip.ToString();
                if (s.StartsWith("169.254.")) continue;

                bool looksLikeHotspot =
                    s.StartsWith("192.168.137.") ||
                    nic.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) ||
                    nic.Name.Contains('*');
                if (!looksLikeHotspot) continue;

                uint m = ToUInt(mask);
                if (m == 0) continue;
                return new Hotspot(nic, ToUInt(ip), m);
            }
            catch { /* странный адаптер — пропускаем */ }
        }
        return null;
    }

    /// <summary>Вызывается для каждого пакета (в потоке перехвата).</summary>
    void OnPacket(object sender, PacketCapture e)
    {
        var d = e.Data;
        if (d.Length < 34) return;
        if (d[12] != 0x08 || d[13] != 0x00) return;   // только IPv4 (общий доступ Windows работает только по IPv4)

        uint src = (uint)(d[26] << 24 | d[27] << 16 | d[28] << 8 | d[29]);
        uint dst = (uint)(d[30] << 24 | d[31] << 16 | d[32] << 8 | d[33]);

        bool srcIn = (src & _mask) == _net;
        bool dstIn = (dst & _mask) == _net;
        if (srcIn == dstIn) return;   // устройство↔устройство, устройство↔ноутбук и прочее не интернет

        bool up = srcIn;                          // true — устройство отправляет, false — получает
        uint client = up ? src : dst;
        uint remote = up ? dst : src;
        if (client == _gw) return;
        if ((remote >> 24) >= 224) return;        // мультикаст (224+) и броадкаст (255.255.255.255)

        ulong mac = ReadMac(d, up ? 6 : 0);       // MAC источника или получателя в Ethernet-кадре
        int bytes = d.Length - 14;                // без заголовка Ethernet

        lock (_lock)
        {
            if (!_devices.TryGetValue(mac, out var dev))
            {
                dev = new Device { Mac = MacToString(mac) };
                dev.Today = GetDay(dev, _dayKey);
                _devices[mac] = dev;
            }
            dev.IpRaw = client;
            dev.LastSeen = DateTime.Now;
            dev.Today[up ? 1 : 0] += bytes;
        }
    }

    // ───────────────────────── данные для окна ─────────────────────────

    /// <summary>Вызывать раз в секунду: заодно считает текущую скорость и переключает день.</summary>
    public List<Row> Snapshot()
    {
        var rows = new List<Row>();
        lock (_lock)
        {
            var key = TodayKey();
            if (key != _dayKey)
            {
                _dayKey = key;
                foreach (var d in _devices.Values)
                {
                    d.Today = GetDay(d, key);
                    d.PrevDown = 0;
                    d.PrevUp = 0;
                }
            }

            var monthPrefix = key.Substring(0, 7);
            long now = _sw.ElapsedMilliseconds;
            double dt = Math.Max(0.2, (now - _lastSnapMs) / 1000.0);
            _lastSnapMs = now;

            foreach (var d in _devices.Values)
            {
                long down = d.Today[0], up = d.Today[1];
                double speedDown = Math.Max(0, down - d.PrevDown) / dt;
                double speedUp = Math.Max(0, up - d.PrevUp) / dt;
                d.PrevDown = down;
                d.PrevUp = up;

                long month = 0, total = 0;
                foreach (var kv in d.Days)
                {
                    long sum = kv.Value[0] + kv.Value[1];
                    total += sum;
                    if (kv.Key.StartsWith(monthPrefix, StringComparison.Ordinal)) month += sum;
                }

                rows.Add(new Row(d.Mac, d.Name, IpToString(d.IpRaw), d.LastSeen,
                                 down, up, month, total, speedDown, speedUp));
            }
        }
        return rows.OrderByDescending(r => r.TodayDown + r.TodayUp).ToList();
    }

    public string GetName(string mac)
    {
        if (!TryParseMac(mac, out var m)) return "";
        lock (_lock) return _devices.TryGetValue(m, out var d) ? d.Name : "";
    }

    public void Rename(string mac, string name)
    {
        if (!TryParseMac(mac, out var m)) return;
        lock (_lock) { if (_devices.TryGetValue(m, out var d)) d.Name = name; }
        Save();
    }

    public void Forget(string mac)
    {
        if (!TryParseMac(mac, out var m)) return;
        lock (_lock) _devices.Remove(m);
        Save();
    }

    public void ResetAll()
    {
        lock (_lock)
        {
            foreach (var d in _devices.Values)
            {
                d.Days.Clear();
                d.Today = GetDay(d, _dayKey);
                d.PrevDown = 0;
                d.PrevUp = 0;
            }
        }
        Save();
    }

    // ───────────────────────── сохранение ─────────────────────────

    void Load()
    {
        try
        {
            if (!File.Exists(_file)) return;
            var list = JsonSerializer.Deserialize<List<Device>>(File.ReadAllText(_file));
            if (list == null) return;
            foreach (var d in list)
            {
                if (!TryParseMac(d.Mac, out var mac)) continue;
                if (IPAddress.TryParse(d.Ip, out var ip)) d.IpRaw = ToUInt(ip);
                d.Today = GetDay(d, _dayKey);
                d.PrevDown = d.Today[0];
                d.PrevUp = d.Today[1];
                _devices[mac] = d;
            }
        }
        catch { /* битый файл — начинаем с нуля */ }
    }

    public void Save()
    {
        try
        {
            string json;
            lock (_lock)
            {
                foreach (var d in _devices.Values) d.Ip = IpToString(d.IpRaw);
                json = JsonSerializer.Serialize(_devices.Values.ToList(),
                    new JsonSerializerOptions { WriteIndented = true });
            }
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _file, true);
        }
        catch { }
    }

    // ───────────────────────── мелкие помощники ─────────────────────────

    static string TodayKey() => DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    static long[] GetDay(Device d, string key)
    {
        if (!d.Days.TryGetValue(key, out var arr))
        {
            arr = new long[2];
            d.Days[key] = arr;
        }
        return arr;
    }

    static ulong ReadMac(ReadOnlySpan<byte> d, int offset)
    {
        ulong m = 0;
        for (int i = 0; i < 6; i++) m = (m << 8) | d[offset + i];
        return m;
    }

    static string MacToString(ulong m) =>
        string.Join(":", Enumerable.Range(0, 6).Select(i => ((m >> (40 - 8 * i)) & 0xFF).ToString("X2")));

    static bool TryParseMac(string s, out ulong mac) =>
        ulong.TryParse(s.Replace(":", ""), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out mac);

    static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    static string IpToString(uint ip) =>
        ip == 0 ? "" : $"{ip >> 24}.{(ip >> 16) & 255}.{(ip >> 8) & 255}.{ip & 255}";
}
