using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;

namespace RemoteWinDoctor.Services;

/// <summary>
/// Native (no PowerShell) implementation of the Windows Repairs scan and fixes. Output lines use the
/// same RWC| / RWD| formats as the old scripts, so WindowsRepairHelper.ParseScan and
/// OfficeNetworkWizard.ParseSteps keep working. Every fix exports the keys it touches to a .reg file first.
/// </summary>
public sealed class WindowsRepairNative
{
    private const string HKLMc = "HKEY_LOCAL_MACHINE\\SOFTWARE\\Classes\\";
    private const string DefenderNs = @"root\Microsoft\Windows\Defender";
    private const string OpenCmd = "\"%1\" %*";
    private const string ShowAll = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Advanced\Folder\Hidden\SHOWALL";
    private const string CdClass = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Class\{4d36e965-e325-11ce-bfc1-08002be10318}";

    private static readonly (string Ext, string Prog)[] Assoc =
        { (".exe", "exefile"), (".lnk", "lnkfile"), (".bat", "batfile"), (".cmd", "cmdfile"), (".com", "comfile"), (".msi", "Msi.Package") };
    private static readonly string[] CmdKeys = { "exefile", "batfile", "cmdfile", "comfile" };

    private static readonly (string Key, string Name, string Label)[] PolicyChecks =
    {
        (@"Software\Microsoft\Windows\CurrentVersion\Policies\System", "DisableTaskMgr", "Task Manager is blocked"),
        (@"Software\Microsoft\Windows\CurrentVersion\Policies\System", "DisableRegistryTools", "Registry Editor is blocked"),
        (@"Software\Policies\Microsoft\Windows\System", "DisableCMD", "Command Prompt is blocked"),
        (@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoRun", "Run dialog is hidden"),
        (@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoFolderOptions", "Folder Options is hidden"),
        (@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoControlPanel", "Control Panel and Settings are blocked"),
    };

    private static readonly string[] IfeoRoots =
    {
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Image File Execution Options"
    };

    private readonly NativeTarget _t;
    private readonly NativeRegistry _r;
    private readonly string[] _sids;
    private readonly bool _local;

    private sealed record AssocProb(string Kind, string? Path, string Text, string? Target);
    private sealed record PolicyProb(string Path, string Name, string Text);
    private sealed record IfeoProb(string Path, string Exe, string Debugger);

    public WindowsRepairNative(NativeTarget t)
    {
        _t = t;
        _local = t.IsLocal;
        _r = new NativeRegistry(t.Session);
        _sids = _r.SubKeys("HKEY_USERS").Where(s => Regex.IsMatch(s, @"^S-1-5-21-[\d-]+$")).ToArray();
    }

    private static string Check(string id, string status, int fix, string title, string detail) => $"RWC|{id}|{status}|{fix}|{title}|{detail}";
    private static string Report(string status, string title, string detail) => $"RWD|{status}|{title}|{detail}";

    private string UserName(string sid)
    {
        return _t.AccountForSid(sid);
    }

    // ---------------- detection helpers (shared by scan and fix) ----------------

    private static string? TargetPath(string? cmd)
    {
        if (cmd == null) return null;
        var m = Regex.Match(cmd, "^\\s*\"?([^\"]+?\\.(exe|com|bat|cmd|scr|vbs|js))", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private List<AssocProb> AssocProblems()
    {
        var res = new List<AssocProb>();
        foreach (var (ext, prog) in Assoc)
        {
            var v = _r.GetString(HKLMc + ext, "");
            if (v != prog) res.Add(new("hklm", null, $"{ext} is linked to '{v}' instead of {prog}", null));
        }
        foreach (var c in CmdKeys)
        {
            var v = _r.GetString($"{HKLMc}{c}\\shell\\open\\command", "");
            if (v != OpenCmd) res.Add(new("hklm", null, $"{c} opens through: {v}", v));
        }
        if (_r.Get(HKLMc + "lnkfile", "IsShortcut") == null)
            res.Add(new("hklm", null, "lnkfile lost its IsShortcut flag", null));

        foreach (var sid in _sids)
        {
            var u = UserName(sid);
            foreach (var (ext, prog) in Assoc)
            {
                var p = $"HKEY_USERS\\{sid}\\Software\\Classes\\{ext}";
                if (!_r.HasKey(p)) continue;
                var d = _r.GetString(p, "");
                var cmd = _r.GetString(p + "\\shell\\open\\command", "");
                if (string.IsNullOrEmpty(cmd) && !string.IsNullOrEmpty(d)) cmd = _r.GetString($"HKEY_USERS\\{sid}\\Software\\Classes\\{d}\\shell\\open\\command", "");
                if ((!string.IsNullOrEmpty(d) && d != prog) || !string.IsNullOrEmpty(cmd))
                    res.Add(new("user", p, $"{u} overrides {ext} -> {(!string.IsNullOrEmpty(cmd) ? cmd : d)}", cmd));
            }
            foreach (var cls in new[] { "exefile", "lnkfile" })
            {
                var p = $"HKEY_USERS\\{sid}\\Software\\Classes\\{cls}";
                if (_r.HasKey(p + "\\shell") || _r.HasKey(p + "\\DefaultIcon"))
                    res.Add(new("user", p, $"{u} overrides {cls}", _r.GetString(p + "\\shell\\open\\command", "")));
            }
            foreach (var ext in new[] { ".lnk", ".exe" })
            {
                var p = $"HKEY_USERS\\{sid}\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\FileExts\\{ext}\\UserChoice";
                if (!_r.HasKey(p)) continue;
                var prog = _r.GetString(p, "ProgId");
                res.Add(new("choice", p, $"{u} set 'Open with' for {ext} to {prog}", prog != null && prog.StartsWith("Applications\\") ? prog[13..] : null));
            }
        }
        return res;
    }

    private List<PolicyProb> PolicyProblems()
    {
        var res = new List<PolicyProb>();
        var roots = new List<(string Path, string Who)> { ("HKEY_LOCAL_MACHINE", "all users") };
        roots.AddRange(_sids.Select(s => ($"HKEY_USERS\\{s}", UserName(s))));
        foreach (var (rp, who) in roots)
            foreach (var (key, name, label) in PolicyChecks)
            {
                var p = $"{rp}\\{key}";
                if (_r.GetInt(p, name) is int v && v != 0) res.Add(new(p, name, $"{label} ({who})"));
            }
        if (_r.GetInt(ShowAll, "CheckedValue") is int cv && cv != 1)
            res.Add(new(ShowAll, "CheckedValue", "Show hidden files option is disabled (common USB-virus trick)"));
        return res;
    }

    private List<IfeoProb> IfeoProblems()
    {
        // IFEO is shared between the 64- and 32-bit views, so the same entry can show up under both roots
        var seen = new HashSet<string>();
        var res = new List<IfeoProb>();
        foreach (var root in IfeoRoots)
            foreach (var k in _r.SubKeys(root))
            {
                var dbg = _r.GetString($"{root}\\{k}", "Debugger");
                if (!string.IsNullOrEmpty(dbg) && seen.Add(k + "|" + dbg)) res.Add(new($"{root}\\{k}", k, dbg));
            }
        return res;
    }

    private IEnumerable<string> IconCacheFiles()
    {
        var users = Path.Combine(_t.FilePath(@"C:\Users"));
        if (!Directory.Exists(users)) yield break;
        foreach (var u in Directory.EnumerateDirectories(users))
        {
            var local = Path.Combine(u, "AppData", "Local");
            var f1 = Path.Combine(local, "IconCache.db");
            if (File.Exists(f1)) yield return f1;
            var explorer = Path.Combine(local, "Microsoft", "Windows", "Explorer");
            if (Directory.Exists(explorer))
                foreach (var f in Directory.EnumerateFiles(explorer, "iconcache_*.db")) yield return f;
        }
    }

    // ---------------- scan ----------------

    public string Scan()
    {
        var sb = new StringBuilder();
        void Add(string line) => sb.AppendLine(line);

        // 1. File associations
        var probs = AssocProblems();
        if (probs.Count == 0) Add(Check("assoc", "ok", 0, "Program and shortcut associations", ".exe, .lnk, .bat, .cmd, .com and .msi open the Windows way."));
        else
        {
            var paths = probs.Select(p => TargetPath(p.Target)).Where(p => p != null).Distinct().ToList();
            var extra = paths.Count > 0 ? " | Points to: " + string.Join(", ", paths.Select(p => ExistsOnTarget(p!) ? $"{p} (still on disk)" : p)) : "";
            Add(Check("assoc", "problem", 1, "Program and shortcut associations", string.Join("; ", probs.Select(p => p.Text)) + extra));
        }

        // 2. Icon cache
        long size = 0; int n = 0;
        try { foreach (var f in IconCacheFiles()) { try { size += new FileInfo(f).Length; n++; } catch { } } } catch (IOException) { }
        Add(Check("iconcache", "info", 1, "Icon cache", $"{n} cache files, {size / 1048576.0:N1} MB. Rebuild it when icons look wrong or blank, or after fixing associations."));

        // 3. Blocked system tools
        var pol = PolicyProblems();
        var domain = _t.Query("SELECT PartOfDomain FROM Win32_ComputerSystem").FirstOrDefault()?.CimInstanceProperties["PartOfDomain"]?.Value is true;
        if (pol.Count == 0) Add(Check("policies", "ok", 0, "Blocked system tools", "Task Manager, Registry Editor, Command Prompt, Run and Folder Options are not blocked."));
        else Add(Check("policies", "problem", 1, "Blocked system tools", string.Join("; ", pol.Select(p => p.Text)) + (domain ? " | This PC is on a domain: these may be company policy and can come back." : "")));

        // 4. Hijacked programs (IFEO debugger)
        var ifeo = IfeoProblems();
        if (ifeo.Count == 0) Add(Check("ifeo", "ok", 0, "Hijacked programs", "No program is redirected to another one when it starts."));
        else Add(Check("ifeo", "problem", 1, "Hijacked programs", string.Join("; ", ifeo.Select(i => $"{i.Exe} starts {i.Debugger} instead"))));

        // 5. Proxy
        var px = new List<string>();
        foreach (var sid in _sids)
        {
            var p = $"HKEY_USERS\\{sid}\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings";
            if (_r.GetInt(p, "ProxyEnable") == 1) px.Add($"{UserName(sid)}: proxy {_r.GetString(p, "ProxyServer")}");
            var pac = _r.GetString(p, "AutoConfigURL");
            if (!string.IsNullOrEmpty(pac)) px.Add($"{UserName(sid)}: setup script {pac}");
        }
        if (px.Count == 0) Add(Check("proxy", "ok", 0, "Proxy settings", "No proxy is set; connections go out directly."));
        else Add(Check("proxy", "info", 1, "Proxy settings", string.Join("; ", px) + " | Fine if a VPN or proxy app you use set it. If websites do not open with that app closed, turn it off."));

        // 6. CD/DVD drive filters
        var filters = Filters();
        var cd = _t.Query("SELECT Name, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPClass = 'CDROM'");
        var bad = cd.Where(c => NativeTarget.Num(c, "ConfigManagerErrorCode") != 0).ToList();
        if (bad.Count > 0 && filters.Count > 0)
            Add(Check("cdfilters", "problem", 1, "CD/DVD drive", $"{NativeTarget.Str(bad[0], "Name")} has error code {NativeTarget.Num(bad[0], "ConfigManagerErrorCode")}; leftover filter drivers: {string.Join(", ", filters)}"));
        else if (bad.Count > 0)
            Add(Check("cdfilters", "problem", 0, "CD/DVD drive", $"{NativeTarget.Str(bad[0], "Name")} has error code {NativeTarget.Num(bad[0], "ConfigManagerErrorCode")}. No filter drivers, so this is a driver or hardware problem."));
        else if (cd.Count == 0)
            Add(Check("cdfilters", "ok", 0, "CD/DVD drive", filters.Count > 0 ? $"No drive present; filters {string.Join(", ", filters)} left alone." : "No CD/DVD drive present."));
        else
            Add(Check("cdfilters", "ok", 0, "CD/DVD drive", filters.Count > 0 ? $"Working. Filters from burning software ({string.Join(", ", filters)}) left alone." : "Working."));

        // 7. Windows Update services
        var wu = new[] { "wuauserv", "BITS", "CryptSvc", "UsoSvc" }.Select(_t.Service).Where(s => s != null && NativeTarget.Str(s, "StartMode") == "Disabled").ToList();
        if (wu.Count == 0) Add(Check("wu", "ok", 0, "Windows Update services", "Update, BITS, Cryptographic and Orchestrator services can start."));
        else Add(Check("wu", "info", 1, "Windows Update services", "Disabled: " + string.Join(", ", wu.Select(s => NativeTarget.Str(s!, "DisplayName"))) + " | Fine if updates were blocked on purpose; Store and Defender updates also need them."));

        // 8. Malware scan
        var mp = _t.Query(DefenderNs, "SELECT * FROM MSFT_MpComputerStatus").FirstOrDefault();
        if (mp == null) Add(Check("defender", "info", 0, "Malware scan (Defender)", "Defender status is unavailable; another antivirus is probably in charge."));
        else
        {
            var parts = new List<string>();
            if (mp.CimInstanceProperties["RealTimeProtectionEnabled"]?.Value is not true) parts.Add("Real-time protection is off");
            parts.Add($"Definitions {NativeTarget.Num(mp, "AntivirusSignatureAge")} day(s) old");
            if (mp.CimInstanceProperties["QuickScanEndTime"]?.Value is DateTime q) parts.Add($"last quick scan {(int)(DateTime.Now - q).TotalDays} day(s) ago"); else parts.Add("no quick scan on record");
            var threats = _t.Query(DefenderNs, "SELECT ThreatID FROM MSFT_MpThreat").Count;
            if (threats > 0) parts.Add($"{threats} threat(s) in history");
            Add(Check("defender", "info", mp.CimInstanceProperties["AMServiceEnabled"]?.Value is true ? 1 : 0, "Malware scan (Defender)", string.Join(", ", parts)));
        }
        return sb.ToString();
    }

    private List<string> Filters()
    {
        var list = new List<string>();
        foreach (var n in new[] { "UpperFilters", "LowerFilters" })
            if (_r.Get(CdClass, n) is string[] a) list.AddRange(a.Where(x => !string.IsNullOrEmpty(x)));
        return list;
    }

    private bool ExistsOnTarget(string winPath)
    {
        try { return File.Exists(_t.FilePath(winPath)); } catch { return false; }
    }

    // ---------------- fixes ----------------

    public string Fix(string id)
    {
        if (_local && !new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            return Report("fail", "Administrator rights needed", "Run RemoteWinDoctor as administrator and try again.");

        var sb = new StringBuilder();
        void R(string status, string title, string detail) => sb.AppendLine(Report(status, title, detail));

        var backupDir = $@"C:\ProgramData\RemoteWinDoctor\RegBackup-{DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)}";
        int bkn = 0;
        void Backup(string path)
        {
            if (!_r.HasKey(path)) return;
            var dir = _t.FilePath(backupDir);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, $"{++bkn:00}.reg"), _r.ExportReg(path), Encoding.Unicode);
        }
        void Done()
        {
            if (bkn > 0) R("info", "Backup saved", $"{backupDir} - double-click a .reg file there to undo.");
        }

        switch (id)
        {
            case "assoc":
            {
                var probs = AssocProblems();
                var paths = probs.Select(p => TargetPath(p.Target)).Where(p => p != null).Distinct().ToList();
                if (probs.Any(p => p.Kind == "hklm"))
                {
                    foreach (var (ext, _) in Assoc) Backup(HKLMc + ext);
                    foreach (var c in CmdKeys.Append("lnkfile")) Backup(HKLMc + c);
                    foreach (var (ext, prog) in Assoc) _r.SetString(HKLMc + ext, "", prog);
                    foreach (var c in CmdKeys)
                    {
                        var k = $"{HKLMc}{c}\\shell\\open\\command";
                        _r.SetString(k, "", OpenCmd);
                        if (c == "exefile" || _r.Get(k, "IsolatedCommand") != null) _r.SetString(k, "IsolatedCommand", OpenCmd);
                    }
                    if (_r.Get(HKLMc + "lnkfile", "IsShortcut") == null) _r.SetString(HKLMc + "lnkfile", "IsShortcut", "");
                }
                foreach (var pr in probs.Where(p => p.Kind != "hklm"))
                {
                    Backup(pr.Path!);
                    _r.DeleteKeyRecursive(pr.Path!);
                    if (pr.Kind == "choice")
                    {
                        var parent = pr.Path![..pr.Path!.LastIndexOf('\\')];
                        foreach (var sub in new[] { "OpenWithList", "OpenWithProgids" }) { Backup($"{parent}\\{sub}"); _r.DeleteKeyRecursive($"{parent}\\{sub}"); }
                    }
                }
                var left = AssocProblems();
                if (probs.Count == 0) R("ok", "Associations", "Nothing to fix.");
                else if (left.Count == 0) R("ok", "Associations restored", $"{probs.Count} setting(s) put back to the Windows default.");
                else R("fail", "Some associations could not be restored", string.Join("; ", left.Select(l => l.Text)));
                foreach (var t in paths)
                    if (ExistsOnTarget(t!)) R("warn", "Program that took over is still on disk", $"{t} - scan it with Defender; if it is malware it will change these settings again.");
                if (probs.Count > 0) R("info", "Refresh icons", "Run Rebuild icon cache, or sign out and back in, to see the right icons.");
                Done();
                break;
            }
            case "iconcache":
            {
                KillExplorer();
                Thread.Sleep(2000);
                int n = 0;
                foreach (var f in IconCacheFiles().ToList()) { try { File.Delete(f); if (!File.Exists(f)) n++; } catch { } }
                R("ok", "Icon cache cleared", $"{n} cache file(s) removed; Windows rebuilds them automatically.");
                Thread.Sleep(3000);
                if (!ExplorerRunning() && _local)
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = true }); } catch { }
                    Thread.Sleep(2000);
                }
                if (ExplorerRunning()) R("ok", "Explorer restarted", "Taskbar and desktop are back.");
                else R("warn", "Explorer did not restart", "On the target PC press Ctrl+Shift+Esc, File > Run new task, type explorer and press Enter (or sign out and back in).");
                Done();
                break;
            }
            case "policies":
            {
                var pol = PolicyProblems();
                foreach (var p in pol)
                {
                    Backup(p.Path);
                    if (p.Name == "CheckedValue") _r.SetDword(p.Path, "CheckedValue", 1);
                    else _r.DeleteValue(p.Path, p.Name);
                }
                var left = PolicyProblems();
                if (pol.Count == 0) R("ok", "Blocked tools", "Nothing to fix.");
                else if (left.Count == 0) R("ok", "System tools unblocked", string.Join("; ", pol.Select(p => p.Text)));
                else R("fail", "Some blocks could not be removed", string.Join("; ", left.Select(l => l.Text)));
                if (pol.Count > 0) R("info", "Sign out", "Some blocks clear only after the user signs out and back in.");
                Done();
                break;
            }
            case "ifeo":
            {
                var ifeo = IfeoProblems();
                foreach (var i in ifeo) { Backup(i.Path); _r.DeleteValue(i.Path, "Debugger"); }
                var left = IfeoProblems();
                if (ifeo.Count == 0) R("ok", "Hijacked programs", "Nothing to fix.");
                else if (left.Count == 0) R("ok", "Redirects removed", string.Join("; ", ifeo.Select(i => $"{i.Exe} starts normally again")));
                else R("fail", "Some redirects could not be removed", string.Join(", ", left.Select(l => l.Exe)));
                foreach (var i in ifeo)
                {
                    var t = TargetPath(i.Debugger);
                    if (t != null && ExistsOnTarget(t)) R("warn", "Redirect target still on disk", $"{t} - scan it with Defender if you did not install it yourself.");
                }
                Done();
                break;
            }
            case "proxy":
            {
                int n = 0;
                foreach (var sid in _sids)
                {
                    var p = $"HKEY_USERS\\{sid}\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings";
                    if (_r.GetInt(p, "ProxyEnable") == 1 || !string.IsNullOrEmpty(_r.GetString(p, "AutoConfigURL")))
                    {
                        Backup(p);
                        _r.SetDword(p, "ProxyEnable", 0);
                        _r.DeleteValue(p, "AutoConfigURL");
                        if (_r.GetInt(p, "ProxyEnable") == 0 && string.IsNullOrEmpty(_r.GetString(p, "AutoConfigURL"))) { n++; R("ok", "Proxy turned off", UserName(sid)); }
                        else R("fail", "Proxy still set", UserName(sid));
                    }
                }
                if (n == 0) R("ok", "Proxy", "Nothing to change.");
                else R("info", "If it comes back", "A running VPN or proxy app sets it again; close or reconfigure that app.");
                Done();
                break;
            }
            case "cdfilters":
            {
                Backup(CdClass);
                foreach (var v in new[] { "UpperFilters", "LowerFilters" }) _r.DeleteValue(CdClass, v);
                if (_r.Get(CdClass, "UpperFilters") == null && _r.Get(CdClass, "LowerFilters") == null)
                    R("ok", "CD/DVD filters removed", "Restart the PC; the drive should appear in File Explorer. Burning software may need to be reinstalled.");
                else R("fail", "Filters could not be removed", CdClass);
                Done();
                break;
            }
            case "wu":
            {
                foreach (var (name, mode) in new[] { ("wuauserv", "Manual"), ("BITS", "Manual"), ("CryptSvc", "Automatic"), ("UsoSvc", "Automatic") })
                {
                    var s = _t.Service(name);
                    if (s == null || NativeTarget.Str(s, "StartMode") != "Disabled") continue;
                    Backup($@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{name}");
                    _t.SetServiceStartMode(name, mode);
                    var after = _t.Service(name);
                    var display = NativeTarget.Str(s, "DisplayName");
                    if (after != null && NativeTarget.Str(after, "StartMode") != "Disabled") R("ok", display, $"Startup set to {mode}");
                    else R("fail", display, "Still disabled; an update-blocker tool may be protecting it.");
                }
                Done();
                break;
            }
            case "defender":
            {
                var start = DateTime.Now;
                try
                {
                    var p = new CimMethodParametersCollection { CimMethodParameter.Create("ScanType", (byte)1, CimType.UInt8, CimFlags.In) };
                    var opts = new CimOperationOptions { Timeout = TimeSpan.FromMinutes(20) };
                    _t.Session.InvokeMethod(DefenderNs, "MSFT_MpScan", "Start", p, opts);
                }
                catch (CimException ex) { R("fail", "Quick scan could not run", ex.Message); Done(); break; }
                var found = _t.Query(DefenderNs, "SELECT ThreatID, InitialDetectionTime FROM MSFT_MpThreatDetection")
                    .Where(d => d.CimInstanceProperties["InitialDetectionTime"]?.Value is DateTime t && t >= start).ToList();
                if (found.Count == 0) R("ok", "Quick scan finished", "No threats found.");
                else
                {
                    var names = found.Select(d => _t.Query(DefenderNs, $"SELECT ThreatName FROM MSFT_MpThreat WHERE ThreatID = {NativeTarget.Str(d, "ThreatID")}").Select(x => NativeTarget.Str(x, "ThreatName")).FirstOrDefault())
                        .Where(x => !string.IsNullOrEmpty(x)).Distinct();
                    R("warn", $"{found.Count} threat(s) found", string.Join(", ", names) + " - Defender handled them with its usual action; check Windows Security > Protection history.");
                }
                Done();
                break;
            }
            default:
                R("fail", "Unknown repair", "");
                break;
        }
        return sb.ToString();
    }

    private bool ExplorerRunning() => _t.Query("SELECT ProcessId FROM Win32_Process WHERE Name = 'explorer.exe'").Count > 0;

    private void KillExplorer()
    {
        foreach (var p in _t.Query("SELECT * FROM Win32_Process WHERE Name = 'explorer.exe'"))
        {
            try { _t.Session.InvokeMethod(p, "Terminate", null); } catch (CimException) { }
        }
    }
}
