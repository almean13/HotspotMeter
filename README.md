# HotspotMeter

**RU** · [English below](#english)

Маленькая программа для Windows, которая считает, сколько трафика потратило каждое устройство, подключённое к хот-споту вашего ноутбука. Работает в фоне, живёт в трее, умеет сама включать хот-спот и менять его настройки.

## Возможности

- Трафик по каждому устройству: скорость сейчас, за сегодня (↓ скачано / ↑ отправлено), за месяц и за всё время
- Имена устройств (двойной клик по строке); имена и статистика сохраняются между запусками
- Вкладка «Настройки»: включение и выключение хот-спота Windows, имя сети, пароль, частота (любая / 2,4 ГГц / 5 ГГц)
- Две галочки автозапуска: «Включать хот-спот при запуске HotspotMeter» и «Запускать HotspotMeter вместе с Windows»
- Крестик сворачивает программу в трей; выход — через меню значка в трее

## Что нужно для работы

1. **Windows 10 (версия 2004 и новее) или Windows 11**, 64-бит. Устанавливать .NET не нужно — он уже внутри `HotspotMeter.exe`.
2. **Npcap** — драйвер захвата пакетов. Он не входит в программу: его лицензия не позволяет раздавать его вместе с чужим ПО, поэтому его нужно скачать самому.
   - Скачайте последнюю версию с **https://npcap.com** («Npcap installer»).
   - Установка — несколько кликов. Режим совместимости с WinPcap включать **не нужно**.
   - Галочку **«Restrict Npcap driver's access to Administrators only»** лучше **не ставить**, иначе HotspotMeter придётся запускать от администратора.
   - Если Npcap не найден, программа покажет в строке состояния ссылку «Скачать Npcap».

## Как пользоваться

1. Установите Npcap и запустите `HotspotMeter.exe`.
2. Включите хот-спот (кнопкой на вкладке «Настройки» или средствами Windows) и подключите устройства.
3. На вкладке «Трафик» появятся устройства. Двойной клик по строке — задать имя.

Данные хранятся в `%AppData%\HotspotMeter` (`data.json` — устройства и статистика, `settings.json` — настройки программы).

## Как это работает

Программа слушает виртуальный адаптер хот-спота (подсеть `192.168.137.x`, её создаёт общий доступ Windows) и считает байты по MAC-адресу устройства. Учитывается только обычный интернет-трафик: мультикаст, броадкаст и общение устройств с самим ноутбуком отбрасываются.

## Сборка из исходников

Нужны Visual Studio 2022 (или .NET 8 SDK) и Windows.

```
dotnet publish -c Release
```

Готовый `HotspotMeter.exe` (один файл с встроенным .NET 8) появится в папке `bin\Release\net8.0-windows10.0.19041.0\win-x64\publish`.

---

## English

A small Windows app that counts how much traffic each device connected to your laptop's hotspot has used. It runs in the background, lives in the tray, and can turn the hotspot on and change its settings for you.

### Features

- Per-device traffic: current speed, today (↓ downloaded / ↑ uploaded), this month and all time
- Device names (double-click a row); names and statistics are kept between runs
- "Настройки" (Settings) tab: turn the Windows hotspot on/off, network name, password, band (any / 2.4 GHz / 5 GHz)
- Two autostart options: "start the hotspot when HotspotMeter starts" and "start HotspotMeter with Windows"
- The close button minimizes to the tray; use the tray icon menu to exit

### Requirements

1. **Windows 10 (version 2004 or newer) or Windows 11**, 64-bit. No need to install .NET — it is built into `HotspotMeter.exe`.
2. **Npcap** (packet capture driver). It is not bundled: its license does not allow redistribution with third-party software, so please install it yourself.
   - Download the latest installer from **https://npcap.com**.
   - WinPcap API-compatible mode is **not** required.
   - Do **not** tick "Restrict Npcap driver's access to Administrators only", otherwise HotspotMeter has to be run as administrator.
   - If Npcap is missing, the status bar shows a "Скачать Npcap" (download Npcap) link.

### Usage

1. Install Npcap and run `HotspotMeter.exe`.
2. Turn the hotspot on (from the Settings tab or with Windows) and connect your devices.
3. Devices appear on the first tab. Double-click a row to name a device.

Data is stored in `%AppData%\HotspotMeter` (`data.json` — devices and statistics, `settings.json` — app settings).

### How it works

The app listens on the hotspot's virtual adapter (subnet `192.168.137.x`, created by Windows Internet Connection Sharing) and counts bytes per device MAC address. Only regular internet traffic is counted: multicast, broadcast and device-to-laptop traffic are ignored.

### Building

Requires Visual Studio 2022 (or the .NET 8 SDK) on Windows.

```
dotnet publish -c Release
```

The single-file `HotspotMeter.exe` (with .NET 8 embedded) is produced in `bin\Release\net8.0-windows10.0.19041.0\win-x64\publish`.
