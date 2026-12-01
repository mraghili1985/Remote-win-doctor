using System.Text.RegularExpressions;
using Microsoft.Management.Infrastructure;

namespace RemoteWinDoctor.Services;

/// <summary>
/// CIM/WMI re-implementation of DiagnosticEngine.GetDeepDiagnosticScript().
/// Produces the same JSON shape so the existing UI keeps working.
/// Not ported for remote targets: PendingUpdateFilesCount.
/// </summary>
public static class CimDiagnosticCollector
{
    private const string Cimv2 = @"root\cimv2";
    private const string Storage = @"root\Microsoft\Windows\Storage";
    private const uint HKLM = 0x80000002;
    private const double GB = 1024.0 * 1024 * 1024;
    private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

    public static Task<Dictionary<string, object?>> CollectAsync(string? ip, string? user, string? pass)
        => Task.Run(() => Collect(ip, user, pass));

    public static Dictionary<string, object?> Collect(string? ip, string? user, string? pass)
    {
        bool isLocal = PowerShellExecutor.IsLocalTarget(ip);
        using var s = CimSessionFactory.Create(ip, user, pass);

        // Probe once without swallowing errors, so a refused connection / bad credentials / UAC token filtering
        // produces a readable message instead of "Sequence contains no elements" further down.
        try { s.QueryInstances(Cimv2, "WQL", "SELECT Caption FROM Win32_OperatingSystem").ToList(); }
        catch (Microsoft.Management.Infrastructure.CimException ex)
        {
            bool denied = ex.NativeErrorCode == Microsoft.Management.Infrastructure.NativeErrorCode.AccessDenied
                || ex.ErrorData?.CimInstanceProperties["error_Code"]?.Value?.ToString() == "5"
                || ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase)
                || (uint)ex.HResult == 0x80070005;
            var hint = denied
                ? " Access denied: use a local administrator account; for a non-built-in local admin also set LocalAccountTokenFilterPolicy=1 on the target (see REMOTE_TEST_GUIDE.md)."
                : " Check that RemoteSetupTarget.bat was run on the target, TCP 5985 is reachable and the credentials are right.";
            throw new InvalidOperationException($"Cannot read the remote PC over WinRM/CIM ({ex.Message.Trim()}).{hint}", ex);
        }

        var cs =Q(s, Cimv2, "SELECT Manufacturer, Model FROM Win32_ComputerSystem").FirstOrDefault();
        var bios = Q(s, Cimv2, "SELECT SMBIOSBIOSVersion FROM Win32_BIOS").FirstOrDefault();
        var os = Q(s, Cimv2, "SELECT Caption, BuildNumber, LastBootUpTime, TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem").First();
        var cpu = Q(s, Cimv2, "SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, CurrentClockSpeed FROM Win32_Processor").FirstOrDefault();

        // ---- Memory
        var dimms = Q(s, Cimv2, "SELECT BankLabel, DeviceLocator, Capacity, Speed, Manufacturer, PartNumber FROM Win32_PhysicalMemory").ToList();
        int slotCount = Q(s, Cimv2, "SELECT MemoryDevices FROM Win32_PhysicalMemoryArray").Sum(a => (int)Num(a, "MemoryDevices"));
        double totalRamGb = Math.Round(Num(os, "TotalVisibleMemorySize") / 1024 / 1024, 2);
        double freeRamGb = Math.Round(Num(os, "FreePhysicalMemory") / 1024 / 1024, 2);
        double installedRamGb = Math.Round(dimms.Sum(d => Num(d, "Capacity")) / GB, 0);
        if (installedRamGb == 0) installedRamGb = Math.Round(totalRamGb, 0);
        double ramPercentFree = totalRamGb > 0 ? Math.Round(freeRamGb / totalRamGb * 100, 1) : 0;

        // Two modules on the same channel is still single-channel, so read the channel letter from the locator.
        var channels = dimms.Select(d =>
        {
            var label = $"{Str(d, "DeviceLocator")} {Str(d, "BankLabel")}";
            var m = Regex.Match(label, @"Channel\s*([A-Z])");
            if (!m.Success) m = Regex.Match(label, @"DIMM\s*([A-Z])\b");
            return m.Success ? m.Groups[1].Value : null;
        }).Where(c => c != null).Distinct().ToList();
        string channelMode = channels.Count >= 2 ? "Dual/Multi-Channel"
            : channels.Count == 1 ? "Single-Channel (Bottleneck)"
            : dimms.Count >= 2 ? "Dual/Multi-Channel (estimated)" : "Single-Channel (Bottleneck)";

        // ---- Storage (root\Microsoft\Windows\Storage is what Get-PhysicalDisk / Get-Volume wrap)
        var disks = Q(s, Storage, "SELECT DeviceId, FriendlyName, MediaType, BusType, HealthStatus, OperationalStatus, Size FROM MSFT_PhysicalDisk")
            .Select(d => new
            {
                DeviceId = Str(d, "DeviceId"),
                FriendlyName = Str(d, "FriendlyName"),
                MediaType = MediaTypeName(Num(d, "MediaType")),
                BusType = BusTypeName(Num(d, "BusType")),
                HealthStatus = HealthName(Num(d, "HealthStatus")),
                OperationalStatus = OpStatusName(d),
                SizeGB = Math.Round(Num(d, "Size") / GB, 1)
            }).ToList();

        var vols = Q(s, Storage, "SELECT DriveLetter, FileSystem, Size, SizeRemaining FROM MSFT_Volume")
            .Where(v => Num(v, "DriveLetter") > 0 && Num(v, "Size") > 0)
            .Select(v => new
            {
                DriveLetter = ((char)(int)Num(v, "DriveLetter")).ToString(),
                FileSystem = Str(v, "FileSystem"),
                SizeGB = Math.Round(Num(v, "Size") / GB, 1),
                FreeGB = Math.Round(Num(v, "SizeRemaining") / GB, 1),
                PercentFree = Math.Round(Num(v, "SizeRemaining") / Num(v, "Size") * 100, 1)
            }).ToList();

        var cPart = Q(s, Storage, "SELECT DiskNumber FROM MSFT_Partition WHERE DriveLetter = 67").FirstOrDefault(); // 67 = 'C'
        var sysDiskNo = cPart != null ? ((int)Num(cPart, "DiskNumber")).ToString() : null;
        var sysPhys = disks.FirstOrDefault(d => d.DeviceId == sysDiskNo);
        string sysDiskType = sysPhys == null ? "Unknown"
            : sysPhys.BusType == "NVMe" ? "NVMe SSD"
            : sysPhys.MediaType == "SSD" ? "SATA SSD"
            : sysPhys.MediaType == "HDD" ? "HDD"
            : $"{sysPhys.BusType} {sysPhys.MediaType}";
        double? cFree = vols.FirstOrDefault(v => v.DriveLetter == "C")?.PercentFree;

        // ---- GPUs (qwMemorySize from the registry beats AdapterRAM, which is a uint32 and caps at 4 GB)
        var gpuRegVram = ReadGpuVram(s);
        var gpus = Q(s, Cimv2, "SELECT Name, AdapterRAM, DriverVersion, VideoProcessor FROM Win32_VideoController")
            .Select(g => new { Name = Str(g, "Name"), AdapterRAM = Num(g, "AdapterRAM"), DriverVersion = Str(g, "DriverVersion"), VideoProcessor = Str(g, "VideoProcessor") })
            .ToList();
        bool hasNvidia = false; double nvidiaVramGb = 0;
        foreach (var g in gpus)
        {
            if (!Regex.IsMatch(g.Name, "NVIDIA|Quadro|GeForce|RTX|GTX|Tesla")) continue;
            hasNvidia = true;
            double bytes = gpuRegVram.TryGetValue(g.Name, out var b) ? b : g.AdapterRAM;
            nvidiaVramGb = Math.Max(nvidiaVramGb, Math.Round(bytes / GB, 1));
        }

        int aiScore; string aiTier; var aiRecs = new List<string>();
        if (hasNvidia)
        {
            if (nvidiaVramGb >= 12) { aiScore = 95; aiTier = "Excellent (Tier S - heavy models: Llama 3 8B/70B Q4, Stable Diffusion XL)"; }
            else if (nvidiaVramGb >= 6) { aiScore = 80; aiTier = "Very good (Tier A - fast 3B-8B quantized models, Whisper Medium)"; }
            else { aiScore = 60; aiTier = "Moderate (Tier B - light 1B-3B models, light image work)"; }
        }
        else
        {
            aiScore = 15; aiTier = "Very weak (Tier D - no CUDA cores, slow CPU-only inference)";
            aiRecs.Add("No NVIDIA GPU; this PC cannot run language models at a usable speed.");
        }
        if (installedRamGb < 16) aiRecs.Add("Less than 16 GB RAM; upgrading to 16 or 32 GB is recommended.");
        if (channelMode.Contains("Single")) aiRecs.Add("RAM runs in single-channel mode, which halves memory bandwidth.");

        // ---- Power / services
        var plan = Q(s, @"root\cimv2\power", "SELECT ElementName, InstanceID FROM Win32_PowerPlan WHERE IsActive = TRUE").FirstOrDefault();
        string powerScheme = "";
        if (plan != null)
        {
            var id = Str(plan, "InstanceID");
            var m = Regex.Match(id, @"\{([0-9a-fA-F-]+)\}");
            powerScheme = $"{(m.Success ? m.Groups[1].Value : id)}  ({Str(plan, "ElementName")})";
        }
        if (plan == null)
        {
            // Win32_PowerPlan is refused in some contexts (e.g. RDP sessions); the registry holds the active GUID.
            var guid = Reg(s, "GetStringValue", @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes", "ActivePowerScheme")
                ?.OutParameters["sValue"]?.Value as string;
            if (!string.IsNullOrEmpty(guid)) powerScheme = guid;
        }
        int? hiberboot =RegDword(s, @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled");
        string sysmain = ServiceState(s, "SysMain");
        string wu = ServiceState(s, "wuauserv");
        int? updateFiles = null; // only counted locally; remote would need CIM_DataFile (very slow)
        if (isLocal)
        {
            try
            {
                var dir = @"C:\Windows\SoftwareDistribution\Download";
                updateFiles = Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count() : 0;
            }
            catch { }
        }

        // ---- Top processes by cumulative CPU seconds (UserModeTime + KernelModeTime are 100 ns units)
        var topProcs = Q(s, Cimv2, "SELECT ProcessId, Name, UserModeTime, KernelModeTime, WorkingSetSize FROM Win32_Process")
            .Where(p => Num(p, "ProcessId") > 4) // skip Idle (0) and System (4), as Get-Process shows no CPU for them
            .Select(p => new
            {
                Id = (int)Num(p, "ProcessId"),
                ProcessName = Path.GetFileNameWithoutExtension(Str(p, "Name")),
                CPU_Sec = Math.Round((Num(p, "UserModeTime") + Num(p, "KernelModeTime")) / 1e7, 1),
                RAM_MB = Math.Round(Num(p, "WorkingSetSize") / (1024.0 * 1024), 1)
            }).OrderByDescending(p => p.CPU_Sec).Take(5).ToList();

        // ---- Device Manager problems (22 = disabled on purpose, 45 = not plugged in: not faults)
        var problemDevices = Q(s, Cimv2, "SELECT Name, DeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0 AND ConfigManagerErrorCode <> 22 AND ConfigManagerErrorCode <> 45")
            .Select(d => new { Name = Str(d, "Name"), DeviceID = Str(d, "DeviceID"), ConfigManagerErrorCode = (int)Num(d, "ConfigManagerErrorCode") }).ToList();

        // ---- Health score (same deductions as the script)
        int score = 100;
        var issues = new List<object>();
        void Add(string id, string text, string detail = "") => issues.Add(new { Id = id, Text = text, Detail = detail });
        if (channelMode.Contains("Single")) { score -= 15; Add("ram-single", "Single-channel RAM (reduced memory bandwidth)"); }
        if (installedRamGb < 8) { score -= 10; Add("ram-low", "Less than 8 GB RAM"); }
        var bad = disks.Where(d => d.HealthStatus != "Healthy").ToList();
        if (bad.Count > 0) { score -= 30; Add("disk-unhealthy", "A disk reports a health status other than Healthy", string.Join("; ", bad.Select(d => $"{d.FriendlyName}: {d.HealthStatus}"))); }
        var cVol = vols.FirstOrDefault(v => v.DriveLetter == "C");
        string cDetail = cVol == null ? "" : $"{cVol.FreeGB} GB free of {cVol.SizeGB} GB";
        if (cFree < 5) { score -= 25; Add("c-space", "Drive C: is almost full (under 5% free)", cDetail); }
        else if (cFree < 15) { score -= 10; Add("c-space", "Drive C: has under 15% free space", cDetail); }
        if (sysDiskType == "HDD") { score -= 15; Add("sys-hdd", "Windows is installed on a mechanical hard drive (HDD)"); }
        if (problemDevices.Count > 0)
        {
            score -= 10;
            Add("devices", $"{problemDevices.Count} device(s) with driver errors in Device Manager",
                string.Join("; ", problemDevices.Take(5).Select(d => $"{d.Name} (error {d.ConfigManagerErrorCode})")));
        }
        LastEventError = null;
        var events = RecentErrors(s, isLocal);
        if (LastEventError != null)
            Add("events-unavailable", "Could not read the System event log", LastEventError);
        if (events.Count > 0)
        {
            score -= Math.Min(15, events.Count * 3);
            Add("events", $"{events.Count} critical system error(s) in the last 24 hours",
                string.Join("\n", events.Take(3).Select(e => $"{e.Time} {e.ProviderName}: {Trim(e.Message, 110)}")));
        }
        if (hiberboot == 1) { score -= 5; Add("fast-startup", "Fast Startup is enabled", "Shutdown saves the kernel state instead of a full shutdown, so driver problems carry over between sessions."); }
        score = Math.Max(0, score);

        DateTime? lastBoot = os.CimInstanceProperties["LastBootUpTime"].Value as DateTime?;
        return new Dictionary<string, object?>
        {
            ["System"] = new
            {
                Manufacturer = cs == null ? "" : Str(cs, "Manufacturer"),
                Model = cs == null ? "" : Str(cs, "Model"),
                BiosVersion = bios == null ? "" : Str(bios, "SMBIOSBIOSVersion"),
                OSCaption = Str(os, "Caption"),
                OSBuild = Str(os, "BuildNumber"),
                UptimeHours = lastBoot is null ? 0 : Math.Round((DateTime.Now - lastBoot.Value).TotalHours, 1),
                LastBoot = lastBoot?.ToString("yyyy-MM-dd HH:mm", Inv)
            },
            ["Processor"] = cpu == null ? null : new
            {
                Name = Str(cpu, "Name"),
                Cores = (int)Num(cpu, "NumberOfCores"),
                Threads = (int)Num(cpu, "NumberOfLogicalProcessors"),
                MaxClockMHz = (int)Num(cpu, "MaxClockSpeed"),
                CurrentClockMHz = (int)Num(cpu, "CurrentClockSpeed")
            },
            ["Memory"] = new
            {
                TotalGB = totalRamGb, InstalledGB = installedRamGb, FreeGB = freeRamGb, PercentFree = ramPercentFree,
                DimmCount = dimms.Count, SlotCount = slotCount, ChannelMode = channelMode,
                Modules = dimms.Select(d => new
                {
                    BankLabel = Str(d, "BankLabel"), DeviceLocator = Str(d, "DeviceLocator"),
                    Capacity = Num(d, "Capacity"), Speed = Num(d, "Speed"),
                    Manufacturer = Str(d, "Manufacturer"), PartNumber = Str(d, "PartNumber")
                }).ToList()
            },
            ["Storage"] = new
            {
                PhysicalDisks = disks,
                Volumes = vols,
                SystemDisk = new { FriendlyName = sysPhys?.FriendlyName, HealthStatus = sysPhys?.HealthStatus ?? "", Type = sysDiskType, PercentFree = cFree }
            },
            ["Health"] = new { Score = score, Issues = issues },
            ["Graphics"] = new { Controllers = gpus, HasNvidiaCuda = hasNvidia, NvidiaVramGB = nvidiaVramGb },
            ["AIReadiness"] = new { Score = aiScore, Tier = aiTier, Recommendations = aiRecs },
            ["OptimizationState"] = new
            {
                PowerScheme = powerScheme, FastStartupEnabled = hiberboot == 1,
                SysMainStatus = sysmain, WindowsUpdateStatus = wu, PendingUpdateFilesCount = updateFiles
            },
            ["TopProcesses"] = topProcs,
            ["ProblemDevices"] = problemDevices,
            ["RecentErrors"] = events,
            ["Collector"] = "cim"
        };
    }

    // ---------- recent critical/error System events (last 24 h) ----------

    [ThreadStatic] private static string? LastEventError;

    private sealed record EventRow(string Time, string ProviderName, int Id, string Message);

    // DCOM 10010/10016 are documented by Microsoft as harmless and flood most logs, so they don't count.
    private static bool IsNoise(string provider, int id)
        => provider == "Microsoft-Windows-DistributedCOM" && (id == 10010 || id == 10016);

    private static string Trim(string m, int max) => m.Length > max ? m[..max] + "..." : m;

    private static List<EventRow> RecentErrors(CimSession s, bool isLocal)
    {
        try { return isLocal ? RecentErrorsLocal() : RecentErrorsCim(s); }
        catch (Exception ex) // event log unreadable (rights, service stopped, rejected query): report it instead of pretending there are none
        {
            LastEventError = ex.Message;
            return new List<EventRow>();
        }
    }

    // Local: EventLogReader (the native Windows Event Log API), newest first.
    private static List<EventRow> RecentErrorsLocal()
    {
        var q = new System.Diagnostics.Eventing.Reader.EventLogQuery("System",
            System.Diagnostics.Eventing.Reader.PathType.LogName,
            "*[System[(Level=1 or Level=2) and TimeCreated[timediff(@SystemTime) <= 86400000]]]")
        { ReverseDirection = true };
        var rows = new List<EventRow>();
        using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(q);
        int seen = 0;
        for (var ev = reader.ReadEvent(); ev != null && seen < 50; ev = reader.ReadEvent())
        {
            using (ev)
            {
                seen++; // PowerShell took the first 50 events, then dropped noise and kept 5
                if (IsNoise(ev.ProviderName ?? "", ev.Id)) continue;
                string msg;
                try { msg = ev.FormatDescription() ?? ""; } catch { msg = ""; }
                rows.Add(new EventRow(ev.TimeCreated?.ToString("HH:mm:ss", Inv) ?? "", ev.ProviderName ?? "", ev.Id, msg));
            }
        }
        return rows.Take(5).ToList();
    }

    // Remote: Win32_NTLogEvent over the same CIM session (no extra firewall rules or RPC).
    private static List<EventRow> RecentErrorsCim(CimSession s)
    {
        // Invariant on purpose: a Persian-calendar culture would produce a year like 1405 that WMI rejects
        var since = DateTime.UtcNow.AddHours(-24).ToString("yyyyMMddHHmmss", Inv) + ".000000+000";
        // Not through Q(): a rejected query must surface as an error, not as "no events"
        var rows = s.QueryInstances(Cimv2, "WQL",
                $"SELECT TimeGenerated, SourceName, EventCode, Message FROM Win32_NTLogEvent WHERE Logfile = 'System' AND EventType = 1 AND TimeGenerated > '{since}'")
            .ToList()
            .Select(e => (Time: e.CimInstanceProperties["TimeGenerated"].Value as DateTime?, Src: Str(e, "SourceName"), Id: (int)Num(e, "EventCode"), Msg: Str(e, "Message")))
            .OrderByDescending(e => e.Time).Take(50)
            .Where(e => !IsNoise(e.Src, e.Id)).Take(5)
            // UTC with a Z suffix: converting to this PC's time zone would mislabel the target's events
            .Select(e => new EventRow(e.Time == null ? "" : e.Time.Value.ToUniversalTime().ToString("HH:mm:ss", Inv) + "Z", e.Src, e.Id, e.Msg))
            .ToList();
        return rows;
    }

    // ---------- helpers ----------

    // A missing namespace/class on an old OS yields empty, like -ErrorAction SilentlyContinue did.
    private static IEnumerable<CimInstance> Q(CimSession s, string ns, string wql)
    {
        try { return s.QueryInstances(ns, "WQL", wql).ToList(); }
        catch (CimException) { return Array.Empty<CimInstance>(); }
    }

    private static string Str(CimInstance i, string p) => i.CimInstanceProperties[p]?.Value?.ToString() ?? "";

    private static double Num(CimInstance i, string p)
    {
        var v = i.CimInstanceProperties[p]?.Value;
        return v == null ? 0 : v is char c ? c : Convert.ToDouble(v);
    }

    private static string ServiceState(CimSession s, string name)
        => Q(s, Cimv2, $"SELECT State FROM Win32_Service WHERE Name = '{name}'").Select(x => Str(x, "State")).FirstOrDefault() ?? "";

    // StdRegProv reads the registry through WMI, so remote targets don't need the Remote Registry service.
    private static CimMethodResult? Reg(CimSession s, string method, string subKey, string? value)
    {
        var p = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("hDefKey", HKLM, CimType.UInt32, CimFlags.In),
            CimMethodParameter.Create("sSubKeyName", subKey, CimType.String, CimFlags.In)
        };
        if (value != null) p.Add(CimMethodParameter.Create("sValueName", value, CimType.String, CimFlags.In));
        try
        {
            var r = s.InvokeMethod(Cimv2, "StdRegProv", method, p);
            return r.ReturnValue?.Value is uint rv && rv == 0 ? r : null;
        }
        catch (CimException) { return null; }
    }

    private static int? RegDword(CimSession s, string key, string name)
    {
        var v = Reg(s, "GetDWORDValue", key, name)?.OutParameters["uValue"]?.Value;
        return v == null ? null : Convert.ToInt32(v);
    }

    private static Dictionary<string, double> ReadGpuVram(CimSession s)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        const string cls = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        var subs = Reg(s, "EnumKey", cls, null)?.OutParameters["sNames"]?.Value as string[];
        foreach (var sub in subs ?? Array.Empty<string>())
        {
            if (sub.Length != 4 || !sub.All(char.IsDigit)) continue;
            var key = $@"{cls}\{sub}";
            var desc = Reg(s, "GetStringValue", key, "DriverDesc")?.OutParameters["sValue"]?.Value as string;
            var qw = Reg(s, "GetQWORDValue", key, "HardwareInformation.qwMemorySize")?.OutParameters["uValue"]?.Value;
            if (!string.IsNullOrEmpty(desc) && qw != null) map[desc] = Convert.ToDouble(qw);
        }
        return map;
    }

    private static string MediaTypeName(double v) => v switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "Unspecified" };
    private static string HealthName(double v) => v switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => "Unknown" };
    private static string BusTypeName(double v) => v switch
    {
        3 => "ATA", 7 => "USB", 8 => "RAID", 10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC",
        16 => "Storage Spaces", 17 => "NVMe", _ => v.ToString()
    };

    private static string OpStatusName(CimInstance d)
    {
        var v = d.CimInstanceProperties["OperationalStatus"]?.Value as ushort[];
        if (v == null || v.Length == 0) return "Unknown";
        return v[0] switch { 2 => "OK", 3 => "Degraded", 5 => "Predictive Failure", 6 => "Error", 10 => "Stopped", _ => v[0].ToString() };
    }
}
