using System.Runtime.InteropServices;

namespace HotspotMeter;

static class Program
{
    // Нужен, чтобы программа нашла wpcap.dll, даже если Npcap установлен без "режима совместимости с WinPcap"
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetDllDirectory(string lpPathName);

    [STAThread]
    static void Main(string[] args)
    {
        // Только одна копия программы одновременно
        using var mutex = new Mutex(true, "HotspotMeter_SingleInstance", out bool isNew);
        if (!isNew) return;

        var npcapDir = Path.Combine(Environment.SystemDirectory, "Npcap");
        if (Directory.Exists(npcapDir)) SetDllDirectory(npcapDir);

        ApplicationConfiguration.Initialize();

        // При автозапуске программа стартует с ключом --tray и сразу прячется в трей
        bool startHidden = args.Contains("--tray");
        Application.Run(new MainForm(startHidden));
    }
}
