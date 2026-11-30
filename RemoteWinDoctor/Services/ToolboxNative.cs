using System.Security.Cryptography;
using System.Text;
using Microsoft.Management.Infrastructure;

namespace RemoteWinDoctor.Services;

/// <summary>
/// Native (no PowerShell) System Toolbox tools and Startup Manager. Text tools return the same lines
/// the scripts printed. A method returns null when the tool has no native path for this target
/// (the caller then falls back to the script).
/// </summary>
public static class ToolboxNative
{
    private const string Approved = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

    // ---------------- text tools ----------------

    public static string ResourceSnapshot(NativeTarget t)
    {
        var sb = new StringBuilder();
        var cpus = t.Query("SELECT LoadPercentage FROM Win32_Processor").Select(c => NativeTarget.Num(c, "LoadPercentage")).ToList();
        sb.AppendLine($"CPU Load: {(cpus.Count > 0 ? cpus.Average() : 0)}%");
        var os = t.Query("SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem").First();
        double total = NativeTarget.Num(os, "TotalVisibleMemorySize"), free = NativeTarget.Num(os, "FreePhysicalMemory");
        double totalGb = Math.Round(total / 1048576, 1), freeGb = Math.Round(free / 1048576, 1);
        sb.AppendLine($"RAM Used: {Math.Round((total - free) / total * 100, 1)}% ({Math.Round(totalGb - freeGb, 1)} GB of {totalGb} GB)");
        foreach (var d in t.Query("SELECT DeviceID, Size, FreeSpace FROM Win32_LogicalDisk WHERE DriveType = 3"))
        {
            double size = Math.Round(NativeTarget.Num(d, "Size") / 1073741824, 1), fr = Math.Round(NativeTarget.Num(d, "FreeSpace") / 1073741824, 1);
            double used = size > 0 ? Math.Round((size - fr) / size * 100, 1) : 0;
            sb.AppendLine($"Disk {NativeTarget.Str(d, "DeviceID")} Used: {used}% ({Math.Round(size - fr, 1)} GB of {size} GB, {fr} GB free)");
        }
        return sb.ToString();
    }

    public static string Battery(NativeTarget t)
    {
        var sb = new StringBuilder();
        var bats = t.Query("SELECT Name, EstimatedChargeRemaining FROM Win32_Battery");
        if (bats.Count == 0) return "No battery detected (desktop PC or battery removed).";
        foreach (var b in bats)
        {
            sb.AppendLine($"Battery: {NativeTarget.Str(b, "Name")}");
            sb.AppendLine($"Charge Remaining: {NativeTarget.Num(b, "EstimatedChargeRemaining")}%");
        }
        var design = t.Query(@"root\wmi", "SELECT DesignedCapacity FROM BatteryStaticData").Select(x => NativeTarget.Num(x, "DesignedCapacity")).FirstOrDefault();
        var full = t.Query(@"root\wmi", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity").Select(x => NativeTarget.Num(x, "FullChargedCapacity")).FirstOrDefault();
        if (design > 0 && full > 0)
        {
            var wear = Math.Round((design - full) / design * 100, 1);
            sb.AppendLine($"Designed Capacity: {design} mWh | Current Full Charge: {full} mWh");
            sb.AppendLine($"Battery Health: {100 - wear}% (Wear: {wear}%)");
            if (wear > 30) sb.AppendLine("[WARNING] Battery has significant wear - consider replacement.");
        }
        else sb.AppendLine("Detailed wear data not available on this device (vendor-specific WMI class missing).");
        return sb.ToString();
    }

    public static string? MemoryTest(NativeTarget t)
    {
        if (!t.IsLocal) return null; // the diagnostic's dialog has to appear on the target's own screen
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mdsched.exe") { UseShellExecute = true });
        return "Scheduling Windows Memory Diagnostic for the next restart...\n[OK] Memory test scheduled. Save your work and restart the PC now to run it.\n" +
               "Results after reboot appear in Event Viewer under Windows Logs > System, source MemoryDiagnostics-Results.";
    }

    public static string RecentErrors(NativeTarget t)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Last 10 System log Errors/Critical events:");
        foreach (var l in Events(t, "System", 10)) sb.AppendLine(l);
        sb.AppendLine();
        sb.AppendLine("Last 5 Application log Errors:");
        foreach (var l in Events(t, "Application", 5)) sb.AppendLine(l);
        return sb.ToString();
    }

    private static IEnumerable<string> Events(NativeTarget t, string log, int count)
    {
        static string Line(DateTime? when, string provider, string msg)
        {
            msg = msg.Split('\n')[0].TrimEnd('\r');
            if (msg.Length > 120) msg = msg[..120] + "...";
            return $"[{when}] {provider}: {msg}";
        }
        var rows = new List<string>();
        try
        {
            if (t.IsLocal)
            {
                var q = new System.Diagnostics.Eventing.Reader.EventLogQuery(log, System.Diagnostics.Eventing.Reader.PathType.LogName, "*[System[(Level=1 or Level=2)]]") { ReverseDirection = true };
                using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(q);
                for (var ev = reader.ReadEvent(); ev != null && rows.Count < count; ev = reader.ReadEvent())
                    using (ev) { string m; try { m = ev.FormatDescription() ?? ""; } catch { m = ""; } rows.Add(Line(ev.TimeCreated, ev.ProviderName ?? "", m)); }
            }
            else
            {
                foreach (var e in t.Query($"SELECT TimeGenerated, SourceName, Message FROM Win32_NTLogEvent WHERE Logfile = '{log}' AND EventType = 1")
                             .OrderByDescending(e => e.CimInstanceProperties["TimeGenerated"].Value as DateTime?).Take(count))
                    rows.Add(Line((e.CimInstanceProperties["TimeGenerated"].Value as DateTime?)?.ToLocalTime(), NativeTarget.Str(e, "SourceName"), NativeTarget.Str(e, "Message")));
            }
        }
        catch { }
        return rows;
    }

    public static string LargestFiles(NativeTarget t)
    {
        var sb = new StringBuilder("Top 20 largest files on C:\\ (excluding Windows/Program Files system folders)...\n");
        var root = t.FilePath(@"C:\");
        var skip = new[] { "Windows", "Program Files", "Program Files (x86)" };
        var top = new List<(long Len, string Path)>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(d);
                    if (dir.TrimEnd('\\').Length <= root.TrimEnd('\\').Length + 0 && skip.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    try { if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue; } catch { continue; }
                    stack.Push(d);
                }
                foreach (var f in Directory.EnumerateFiles(dir))
                {
                    try
                    {
                        var len = new FileInfo(f).Length;
                        if (top.Count < 20 || len > top[^1].Len)
                        {
                            top.Add((len, f)); top = top.OrderByDescending(x => x.Len).Take(20).ToList();
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
        var prefix = root.TrimEnd('\\');
        foreach (var (len, p) in top)
            sb.AppendLine($"{len / 1048576.0,8:N0} MB  {(t.IsLocal ? p : "C:" + p[prefix.Length..])}");
        return sb.ToString();
    }

    public static string? ExportDrivers(NativeTarget t)
    {
        if (!t.IsLocal) return null;
        var dest = $@"C:\DriverBackup\Backup_{DateTime.Now:yyyyMMdd_HHmmss}";
        Directory.CreateDirectory(dest);
        // pnputil exports every third-party driver package: the same set Export-WindowsDriver -Online produces
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("pnputil.exe", $"/export-driver * \"{dest}\"")
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
        p!.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
        p.WaitForExit(600000);
        var count = Directory.GetDirectories(dest).Length;
        return $"Exporting all third-party drivers to {dest} ...\n[OK] Exported {count} driver package(s) to: {dest}\nCopy this folder before reinstalling Windows to restore OEM drivers offline.";
    }

    public static string? DuplicateFiles(NativeTarget t)
    {
        if (!t.IsLocal) return null; // scans the signed-in user's own folders
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop")
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var sb = new StringBuilder("Scanning for duplicate files in Documents/Pictures/Videos/Downloads/Desktop...\n");
        var files = new List<FileInfo>();
        foreach (var r in roots)
            foreach (var f in new DirectoryInfo(r).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                try { if (f.Length > 1048576) files.Add(f); } catch { }
                if (files.Count >= 2000) break;
            }
        double wasted = 0; int sets = 0;
        foreach (var sizeGroup in files.GroupBy(f => f.Length).Where(g => g.Count() > 1))
        {
            var byHash = sizeGroup.GroupBy(f => { try { using var s = File.OpenRead(f.FullName); return Convert.ToHexString(MD5.HashData(s)); } catch { return ""; } });
            foreach (var h in byHash.Where(g => g.Key != "" && g.Count() > 1))
            {
                sets++;
                var mb = Math.Round(h.First().Length / 1048576.0, 1);
                wasted += mb * (h.Count() - 1);
                sb.AppendLine($"Duplicate set ({h.Count()} copies, {mb} MB each):");
                foreach (var f in h) sb.AppendLine($"  {f.FullName}");
            }
        }
        sb.AppendLine(sets == 0 ? "No duplicate files found in the scanned folders." : $"[SUMMARY] {sets} duplicate set(s) found - approx {Math.Round(wasted, 1)} MB reclaimable.");
        return sb.ToString();
    }

    // ---------------- Startup Manager ----------------

    public static List<StartupEntry> StartupEntries(NativeTarget t)
    {
        var r = new NativeRegistry(t.Session);
        var items = new List<StartupEntry>();
        const string hklm = "HKEY_LOCAL_MACHINE";

        bool Enabled(string key, string name) => r.Get(key, name) is byte[] b && b.Length > 0 ? b[0] % 2 == 0 : true;

        string Expand(string p) => t.IsLocal ? Environment.ExpandEnvironmentVariables(p)
            : Environment.ExpandEnvironmentVariables(p.Replace("%SystemRoot%", @"C:\Windows", StringComparison.OrdinalIgnoreCase).Replace("%ProgramFiles%", @"C:\Program Files", StringComparison.OrdinalIgnoreCase));

        void Add(string name, string valueName, string cmd, string target, string scope, string approvedKey)
        {
            string pub = "", desc = "";
            try
            {
                var path = Expand(target);
                if (path.Length > 2 && path[1] == ':')
                {
                    var fp = t.FilePath(path);
                    if (File.Exists(fp)) { var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(fp); pub = (vi.CompanyName ?? "").Trim(); desc = (vi.FileDescription ?? "").Trim(); }
                }
            }
            catch { }
            items.Add(new StartupEntry { Name = name, ValueName = valueName, Command = cmd, Publisher = pub, Description = desc, Scope = scope, ApprovedKey = "Registry::" + approvedKey, Enabled = Enabled(approvedKey, valueName) });
        }

        string Target(string cmd)
        {
            var m = System.Text.RegularExpressions.Regex.Match(cmd, "^\\s*\"([^\"]+)\"");
            if (m.Success) return m.Groups[1].Value;
            m = System.Text.RegularExpressions.Regex.Match(cmd, @"^\s*(.+?\.exe)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : cmd.Trim();
        }

        void RunKey(string runKey, string approvedKey, string scope)
        {
            foreach (var (n, _) in r.Values(runKey))
            {
                if (n.Length == 0) continue;
                var cmd = r.GetString(runKey, n) ?? "";
                Add(n, n, cmd, Target(cmd), scope, approvedKey);
            }
        }

        void Folder(string winFolder, string approvedKey, string scope)
        {
            try
            {
                var dir = t.FilePath(winFolder);
                if (!Directory.Exists(dir)) return;
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles().Where(f => f.Name != "desktop.ini"))
                {
                    var target = Path.Combine(winFolder, f.Name);
                    if (t.IsLocal && f.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                            string tp = sh.CreateShortcut(f.FullName).TargetPath;
                            if (!string.IsNullOrEmpty(tp)) target = tp;
                        }
                        catch { }
                    }
                    Add(Path.GetFileNameWithoutExtension(f.Name), f.Name, target, target, scope, approvedKey);
                }
            }
            catch (IOException) { }
        }

        RunKey($@"{hklm}\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", $@"{hklm}\{Approved}\Run", "All users");
        RunKey($@"{hklm}\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", $@"{hklm}\{Approved}\Run32", "All users");
        Folder(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Startup", $@"{hklm}\{Approved}\StartupFolder", "All users");

        foreach (var sid in r.SubKeys("HKEY_USERS").Where(s => System.Text.RegularExpressions.Regex.IsMatch(s, @"^S-1-5-21-[\d-]+$")))
        {
            var hku = $"HKEY_USERS\\{sid}";
            var acct = t.AccountForSid(sid);
            var user = acct.Contains('\\') ? acct[(acct.IndexOf('\\') + 1)..] : acct;
            RunKey($@"{hku}\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", $@"{hku}\{Approved}\Run", user);
            var profile = r.GetString($@"{hklm}\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}", "ProfileImagePath");
            if (!string.IsNullOrEmpty(profile)) Folder($@"{profile}\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup", $@"{hku}\{Approved}\StartupFolder", user);
        }
        return items.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Same as Task Manager: writes the StartupApproved flag and leaves the program's own entry untouched.</summary>
    public static bool SetStartupEntry(NativeTarget t, string approvedKey, string valueName, bool enable)
    {
        var key = approvedKey.StartsWith("Registry::") ? approvedKey["Registry::".Length..] : approvedKey;
        byte[] bytes = enable
            ? new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }
            : new byte[] { 3, 0, 0, 0 }.Concat(BitConverter.GetBytes(DateTime.Now.ToFileTime())).ToArray();
        return new NativeRegistry(t.Session).SetBinary(key, valueName, bytes);
    }
}
