using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Shturval.Agent;

/// <summary>Короткие запросы WMI. Чего на компьютере нет (датчик, класс) — просто пустой список.</summary>
static class Wmi
{
    public static List<Dictionary<string, object?>> Query(string ns, string query)
    {
        var rows = new List<Dictionary<string, object?>>();
        try
        {
            using var s = new ManagementObjectSearcher(new ManagementScope(ns), new ObjectQuery(query), new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(20) });
            using var list = s.Get();
            foreach (ManagementObject o in list) using (o) rows.Add(Row(o));
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException) { }
        return rows;
    }

    public static Dictionary<string, object?> Row(ManagementBaseObject o)
    {
        var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in o.Properties) d[p.Name] = p.Value;
        return d;
    }

    public static string Str(this Dictionary<string, object?> r, string k) => (r.TryGetValue(k, out var v) ? v?.ToString() : null)?.Trim() ?? "";
    public static double? Num(this Dictionary<string, object?> r, string k)
    {
        if (!r.TryGetValue(k, out var v) || v == null) return null;
        try { return Convert.ToDouble(v); } catch { return null; }
    }
}

/// <summary>Состояние компьютера — те же поля, что присылал агент мониторинга на PowerShell.</summary>
sealed class Metrics
{
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    (long Idle, long Total)? _cpu;
    (DateTime T, long Rx, long Tx)? _net;

    int? Cpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;
        var now = (Idle: idle, Total: kernel + user); // kernel уже включает idle
        var prev = _cpu;
        _cpu = now;
        if (prev == null)
        {
            Thread.Sleep(500);
            return Cpu();
        }
        long total = now.Total - prev.Value.Total;
        return total <= 0 ? null : (int)Math.Round(100.0 * (total - (now.Idle - prev.Value.Idle)) / total);
    }

    static (int? Value, string? Source) CpuTemp()
    {
        foreach (var ns in new[] { @"root\LibreHardwareMonitor", @"root\OpenHardwareMonitor" })
        {
            var t = Wmi.Query(ns, "SELECT Name, Value FROM Sensor WHERE SensorType='Temperature'")
                .Where(r => r.Str("Name") is var n && (n.Contains("Package") || n.Contains("Tctl") || n.Contains("CPU"))).Select(r => r.Num("Value")).Max();
            if (t is > 0) return ((int)Math.Round(t.Value), "lhm");
        }
        static int? Valid(double? c) => c is > 5 and < 125 ? (int)Math.Round(c.Value) : null;
        var acpi = Valid(Wmi.Query(@"root\wmi", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature").Select(r => r.Num("CurrentTemperature") / 10 - 273.15).Max());
        if (acpi != null) return (acpi, "acpi");
        var perf = Valid(Wmi.Query(@"root\cimv2", "SELECT Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation").Select(r => r.Num("Temperature") - 273.15).Max());
        return perf != null ? (perf, "perf") : (null, null);
    }

    static string Health(double? v) => v switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => "Unknown" };
    static string Media(double? v) => v switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "" };
    static string Bus(double? v) => v switch { 3 => "ATA", 7 => "USB", 8 => "RAID", 10 => "SAS", 11 => "SATA", 17 => "NVMe", _ => "" };

    /// <summary>Физические диски; reliability — ещё и температура, износ, наработка (дольше).</summary>
    public static List<Dictionary<string, object?>> Disks(bool reliability)
    {
        var res = new List<Dictionary<string, object?>>();
        try
        {
            using var s = new ManagementObjectSearcher(new ManagementScope(@"root\Microsoft\Windows\Storage"), new ObjectQuery("SELECT * FROM MSFT_PhysicalDisk"));
            using var list = s.Get();
            foreach (ManagementObject o in list)
            {
                using (o)
                {
                    var r = Wmi.Row(o);
                    var health = Health(r.Num("HealthStatus"));
                    var d = new Dictionary<string, object?>
                    {
                        ["name"] = "Disk " + r.Str("DeviceId"),
                        ["model"] = System.Text.RegularExpressions.Regex.Replace(r.Str("FriendlyName"), @"\s+", " "),
                        ["serial"] = r.Str("SerialNumber").TrimEnd('.'),
                        ["media"] = Media(r.Num("MediaType")),
                        ["bus"] = Bus(r.Num("BusType")),
                        ["sizeGB"] = Math.Round((r.Num("Size") ?? 0) / (1L << 30)),
                    };
                    // «неизвестно» (флешки, виртуальные диски) — не признак поломки, тревогу не поднимаем
                    if (health != "Unknown") d["health"] = health;
                    if (reliability)
                    {
                        try
                        {
                            using var rel = o.GetRelated("MSFT_StorageReliabilityCounter");
                            foreach (var c in rel)
                            {
                                using (c)
                                {
                                    var x = Wmi.Row(c);
                                    d["temp"] = x.Num("Temperature") is > 0 and var t ? t : null;
                                    d["wear"] = x.Num("Wear");
                                    d["readErrors"] = x.Num("ReadErrorsUncorrected");
                                    d["powerOnHours"] = x.Num("PowerOnHours");
                                }
                                break;
                            }
                        }
                        catch (Exception ex) when (ex is ManagementException or COMException) { }
                    }
                    res.Add(d);
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException) { }

        // SMART предупреждает о скором отказе
        if (reliability && Wmi.Query(@"root\wmi", "SELECT PredictFailure FROM MSStorageDriver_FailurePredictStatus").Any(r => r.TryGetValue("PredictFailure", out var v) && v is true))
            foreach (var d in res) if (d.TryGetValue("health", out var h) && h as string == "Healthy") d["health"] = "Предсказан отказ (SMART)";
        return res;
    }

    static List<NetworkInterface> Adapters()
    {
        // физические адаптеры: виртуальные (VPN, Hyper-V) в трафик и MAC для Wake-on-LAN не берём
        var hw = Wmi.Query(@"root\StandardCimv2", "SELECT DeviceID FROM MSFT_NetAdapter WHERE HardwareInterface=TRUE").Select(r => r.Str("DeviceID").ToUpperInvariant()).ToHashSet();
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .Where(n => hw.Count == 0 || hw.Contains(n.Id.ToUpperInvariant())).ToList();
    }

    object Net(List<NetworkInterface> ad)
    {
        long rx = 0, tx = 0;
        foreach (var n in ad) { var s = n.GetIPStatistics(); rx += s.BytesReceived; tx += s.BytesSent; }
        var now = DateTime.UtcNow;
        double? rxBps = null, txBps = null;
        if (_net is { } p && (now - p.T).TotalSeconds is > 0.5 and var dt && rx >= p.Rx && tx >= p.Tx)
        {
            rxBps = Math.Round(8 * (rx - p.Rx) / dt);
            txBps = Math.Round(8 * (tx - p.Tx) / dt);
        }
        _net = (now, rx, tx);
        static double Mbps(NetworkInterface n) => n.Speed > 0 ? Math.Round(n.Speed / 1e6) : 0;
        return new
        {
            rxBps, txBps,
            linkMbps = ad.Count > 0 ? ad.Max(n => Mbps(n)) : (double?)null,
            adapters = ad.Select(n => new
            {
                name = n.Name, mac = string.Join("-", n.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2"))),
                speedMbps = Mbps(n), wifi = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211,
            }).ToArray(),
        };
    }

    /// <summary>ИБП по USB Windows видит как батарею; ноутбук отличаем по типу корпуса.</summary>
    static object? Battery()
    {
        var b = Wmi.Query(@"root\cimv2", "SELECT Name, BatteryStatus, EstimatedChargeRemaining, EstimatedRunTime FROM Win32_Battery").FirstOrDefault();
        if (b == null) return null;
        var type = Wmi.Query(@"root\cimv2", "SELECT PCSystemType FROM Win32_ComputerSystem").FirstOrDefault()?.Num("PCSystemType");
        var run = b.Num("EstimatedRunTime");
        return new
        {
            name = b.Str("Name"), laptop = type == 2, charge = b.Num("EstimatedChargeRemaining"),
            // 71582788 минут — «работает от сети», а не прогноз
            runtimeMin = run is > 0 and < 100000 ? run : null,
            onBattery = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline,
        };
    }

    public object Report()
    {
        var os = Wmi.Query(@"root\cimv2", "SELECT Caption, Version, ProductType, FreePhysicalMemory, TotalVisibleMemorySize FROM Win32_OperatingSystem").FirstOrDefault() ?? new();
        var cs = Wmi.Query(@"root\cimv2", "SELECT Domain, UserName FROM Win32_ComputerSystem").FirstOrDefault() ?? new();
        var top = Wmi.Query(@"root\cimv2", "SELECT Name, PercentProcessorTime FROM Win32_PerfFormattedData_PerfProc_Process")
            .Where(r => r.Str("Name") is not ("_Total" or "Idle")).MaxBy(r => r.Num("PercentProcessorTime") ?? 0);
        var (temp, source) = CpuTemp();
        var ad = Adapters();
        double free = os.Num("FreePhysicalMemory") ?? 0, total = os.Num("TotalVisibleMemorySize") ?? 0;
        return new
        {
            hostname = Environment.MachineName,
            domain = cs.Str("Domain"),
            ips = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => a.ToString())
                .Where(a => !a.StartsWith("127.") && !a.StartsWith("169.254.")).Distinct().ToArray(),
            isServer = os.Num("ProductType") is > 1,
            os = $"{os.Str("Caption")} {os.Str("Version")}".Trim(),
            user = cs.Str("UserName") is { Length: > 0 } u ? u : null,
            uptimeSec = Environment.TickCount64 / 1000,
            cpuName = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", "")?.ToString()?.Trim(),
            cpu = Cpu(),
            cpuTemp = temp,
            tempSource = source,
            ram = total > 0 ? (int?)Math.Round(100 * (1 - free / total)) : null,
            ramTotalGB = Math.Round(total / (1 << 20)),
            topProcess = top == null ? null : $"{top.Str("Name")} ({Math.Round((top.Num("PercentProcessorTime") ?? 0) / Environment.ProcessorCount)}%)",
            disks = Disks(reliability: true),
            volumes = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => new
            {
                name = d.Name.TrimEnd('\\'), label = d.VolumeLabel,
                sizeGB = Math.Round(d.TotalSize / (double)(1L << 30), 1), freeGB = Math.Round(d.TotalFreeSpace / (double)(1L << 30), 1),
            }).ToArray(),
            net = Net(ad),
            battery = Battery(),
            agentVersion = AgentInfo.Version,
        };
    }
}

/// <summary>Железо с серийными номерами и установленные программы.</summary>
static class Inventory
{
    public static object Collect()
    {
        const string cim = @"root\cimv2";
        var cs = Wmi.Query(cim, "SELECT Manufacturer, Model FROM Win32_ComputerSystem").FirstOrDefault() ?? new();
        var bios = Wmi.Query(cim, "SELECT SerialNumber, SMBIOSBIOSVersion FROM Win32_BIOS").FirstOrDefault() ?? new();
        var board = Wmi.Query(cim, "SELECT Manufacturer, Product, SerialNumber FROM Win32_BaseBoard").FirstOrDefault() ?? new();
        return new
        {
            maker = cs.Str("Manufacturer"), model = cs.Str("Model"), serial = bios.Str("SerialNumber"), bios = bios.Str("SMBIOSBIOSVersion"),
            board = new { maker = board.Str("Manufacturer"), model = board.Str("Product"), serial = board.Str("SerialNumber") },
            cpus = Wmi.Query(cim, "SELECT Name, NumberOfCores FROM Win32_Processor").Select(r => new { name = r.Str("Name"), cores = r.Num("NumberOfCores") }).ToArray(),
            ram = Wmi.Query(cim, "SELECT DeviceLocator, Capacity, Speed, Manufacturer, PartNumber, SerialNumber FROM Win32_PhysicalMemory").Select(r => new
            {
                slot = r.Str("DeviceLocator"), sizeGB = Math.Round((r.Num("Capacity") ?? 0) / (1L << 30), 1), speed = r.Num("Speed"),
                maker = r.Str("Manufacturer"), part = r.Str("PartNumber"), serial = r.Str("SerialNumber"),
            }).ToArray(),
            disks = Metrics.Disks(reliability: false).Where(d => d["bus"] as string != "USB").ToArray(),
            gpus = Wmi.Query(cim, "SELECT Name FROM Win32_VideoController").Select(r => r.Str("Name")).Where(n => n != "").ToArray(),
            monitors = Wmi.Query(@"root\wmi", "SELECT UserFriendlyName, SerialNumberID FROM WmiMonitorID").Select(r => new { model = Chars(r, "UserFriendlyName"), serial = Chars(r, "SerialNumberID") }).ToArray(),
            software = Software(),
        };
    }

    static string Chars(Dictionary<string, object?> r, string k) =>
        r.TryGetValue(k, out var v) && v is ushort[] a ? new string(a.TakeWhile(c => c != 0).Select(c => (char)c).ToArray()).Trim() : "";

    static object[] Software()
    {
        var all = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        void Read(RegistryKey root, string path)
        {
            using var k = root.OpenSubKey(path);
            foreach (var name in k?.GetSubKeyNames() ?? [])
            {
                using var a = k!.OpenSubKey(name);
                var title = (a?.GetValue("DisplayName") as string)?.Trim();
                // обновления и служебные части программ в список не выводим
                if (string.IsNullOrEmpty(title) || a!.GetValue("SystemComponent") is 1 || a.GetValue("ParentKeyName") is string { Length: > 0 }) continue;
                var version = (a.GetValue("DisplayVersion") as string)?.Trim() ?? "";
                all[title + "|" + version] = new { name = title, version, publisher = (a.GetValue("Publisher") as string)?.Trim() ?? "", date = a.GetValue("InstallDate") as string ?? "" };
            }
        }
        const string un = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        Read(Registry.LocalMachine, un);
        Read(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall");
        foreach (var sid in Registry.Users.GetSubKeyNames().Where(s => s.StartsWith("S-1-5-21-") && !s.EndsWith("_Classes")))
            try { Read(Registry.Users, sid + "\\" + un); } catch { }
        return all.OrderBy(x => x.Key, StringComparer.CurrentCultureIgnoreCase).Select(x => x.Value).ToArray();
    }
}
