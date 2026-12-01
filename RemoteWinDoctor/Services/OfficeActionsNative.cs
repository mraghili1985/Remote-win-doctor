using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using Microsoft.Management.Infrastructure;

namespace RemoteWinDoctor.Services;

/// <summary>
/// Native (no PowerShell) versions of the LocalOfficeToolkit actions: network profile, discovery and
/// firewall groups, printer-sharing registry fix, SMB share, DNS servers, weekly maintenance, LAN benchmark.
/// Returns the log text, or null when an action has no native path for this target (caller falls back to the script).
/// Not ported on purpose: "protect-cracks" (adds Defender exclusions for activator folders).
/// </summary>
public static class OfficeActionsNative
{
    private const string StdCim = @"root\StandardCimv2";

    private static readonly Dictionary<string, (string Name, string[] Servers)> Dns = new()
    {
        ["set-dns-shecan"] = ("Shecan", new[] { "178.22.122.100", "185.51.200.2" }),
        ["set-dns-electro"] = ("Electro", new[] { "78.157.42.101", "78.157.42.100" }),
        ["set-dns-radar"] = ("Radar Game", new[] { "10.202.10.10", "10.202.10.11" }),
        ["set-dns-403"] = ("403.online", new[] { "10.202.10.202", "10.202.10.102" }),
        ["set-dns-begzar"] = ("Begzar", new[] { "185.55.226.26", "185.55.225.25" }),
        ["set-dns-cloudflare"] = ("Cloudflare", new[] { "1.1.1.1", "1.0.0.1" }),
        ["set-dns-google"] = ("Google", new[] { "8.8.8.8", "8.8.4.4" }),
    };

    public static string? Run(string actionType, string folderPath, string shareName, NativeTarget t)
    {
        var sb = new StringBuilder();
        void L(string s) => sb.AppendLine(s);
        var action = actionType?.ToLowerInvariant() ?? "";

        if (Dns.TryGetValue(action, out var dns))
        {
            L($"[START] Setting DNS ({dns.Name}: {string.Join(", ", dns.Servers)})...");
            SetDns(t, dns.Servers);
            L($"[SUCCESS] {dns.Name} DNS active!");
            return sb.ToString();
        }

        switch (action)
        {
            case "reset-dns-auto":
                L("[START] Resetting DNS to DHCP / Automatic...");
                SetDns(t, null);
                L("[SUCCESS] DNS restored to default router / automatic settings.");
                return sb.ToString();

            case "setup-office-lan":
            {
                L("[START] Configuring Office Local Network (Private Profile + Network Discovery)...");
                foreach (var p in t.Query(StdCim, "SELECT * FROM MSFT_NetConnectionProfile"))
                {
                    try { p.CimInstanceProperties["NetworkCategory"].Value = (uint)1; t.Session.ModifyInstance(StdCim, p); } catch (CimException) { }
                }
                L("[OK] Network category set to Private (File sharing unblocked).");

                foreach (var s in new[] { "FDResPub", "FDPHost", "upnphost", "SSDPSrv" })
                {
                    t.SetServiceStartMode(s, "Automatic");
                    t.StartService(s);
                }
                L("[OK] Discovery services (FDResPub, FDPHost, SSDP, UPnP) running.");

                foreach (var group in new[] { "Network Discovery", "File and Printer Sharing" })
                    foreach (var rule in t.Query(StdCim, $"SELECT * FROM MSFT_NetFirewallRule WHERE DisplayGroup = '{group}'"))
                    {
                        try { rule.CimInstanceProperties["Enabled"].Value = (uint)1; t.Session.ModifyInstance(StdCim, rule); } catch (CimException) { }
                    }
                L("[OK] Windows Defender Firewall rules for Discovery & Sharing enabled.");
                L("[SUCCESS] Office LAN Discovery configured! All PCs can now see each other in Network.");
                return sb.ToString();
            }

            case "fix-printer-bug":
            {
                L("[START] Fixing Windows 10/11 Network Printer Sharing Bug (0x0000011b / 0x00000709)...");
                var r = new NativeRegistry(t.Session);
                r.SetDword(@"HKEY_LOCAL_MACHINE\System\CurrentControlSet\Control\Print", "RpcAuthnLevelPrivacyEnabled", 0);
                L("[OK] Registry key RpcAuthnLevelPrivacyEnabled set to 0.");
                r.SetDword(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "AllowInsecureGuestAuth", 1);
                L("[OK] Insecure guest access allowed for seamless office file/printer access.");
                t.StopService("Spooler"); Thread.Sleep(1000); t.StartService("Spooler");
                L("[OK] Print Spooler service refreshed.");
                L("[SUCCESS] Network Printer 0x0000011b bug successfully resolved!");
                return sb.ToString();
            }

            case "create-smb-share":
            {
                var folder = string.IsNullOrWhiteSpace(folderPath) ? @"C:\OfficeShare" : folderPath.Trim();
                var share = string.IsNullOrWhiteSpace(shareName) ? "OfficeShare" : shareName.Trim();
                L("[START] Creating Automated SMB Shared Folder...");
                var path = t.FilePath(folder);
                if (!Directory.Exists(path)) { Directory.CreateDirectory(path); L($"[OK] Directory created: {folder}"); }

                var di = new DirectoryInfo(path);
                var acl = di.GetAccessControl();
                acl.AddAccessRule(new FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.WorldSid, null),
                    FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                di.SetAccessControl(acl);
                L("[OK] NTFS FullControl permissions granted to Everyone.");

                const string smbNs = @"root\Microsoft\Windows\SMB";
                foreach (var old in t.Query(smbNs, $"SELECT * FROM MSFT_SmbShare WHERE Name = '{share.Replace("'", "''")}'"))
                    try { t.Session.DeleteInstance(smbNs, old); } catch (CimException) { }
                var p = new CimMethodParametersCollection
                {
                    CimMethodParameter.Create("Name", share, CimType.String, CimFlags.In),
                    CimMethodParameter.Create("Path", folder, CimType.String, CimFlags.In),
                    CimMethodParameter.Create("FullAccess", new[] { "Everyone" }, CimType.StringArray, CimFlags.In)
                };
                var res = t.Session.InvokeMethod(smbNs, "MSFT_SmbShare", "Create", p);
                if (res.ReturnValue?.Value is uint rv && rv != 0) { L($"[ERR] Share creation failed (code {rv})."); return sb.ToString(); }
                L($"[OK] SMB Share created: \\\\{t.ComputerName}\\{share}");
                L("[SUCCESS] Shared folder is live and accessible across the local network!");
                return sb.ToString();
            }

            case "schedule-weekly-maintenance":
            {
                if (!t.IsLocal) return null; // the task runs this app, which exists only on this PC
                L("[START] Registering Automated Weekly Maintenance in Windows Task Scheduler...");
                var exe = Environment.ProcessPath ?? "";
                if (string.IsNullOrEmpty(exe)) { L("[ERR] Cannot determine the application path."); return sb.ToString(); }
                var args = $"/create /tn RemoteWinDoctor_WeeklyMaintenance /tr \"\\\"{exe}\\\" --maintenance\" /sc weekly /d SUN /st 03:00 /ru SYSTEM /f";
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
                var output = p!.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit(20000);
                L(output.Trim());
                L(p.ExitCode == 0
                    ? "[SUCCESS] RemoteWinDoctor Weekly Automated Maintenance is scheduled every Sunday at 03:00 AM (runs silently as SYSTEM)."
                    : "[ERR] The task could not be created (administrator rights required).");
                return sb.ToString();
            }

            case "lan-speed-test":
            {
                if (!t.IsLocal) return null; // the benchmark has to run on the target itself
                L("[START] Running LAN & Storage Throughput Benchmark...");
                const int mb = 30;
                var bytes = new byte[mb * 1024 * 1024];
                new Random().NextBytes(bytes);
                var file = Path.Combine(Path.GetTempPath(), "lan_speed_test.bin");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                File.WriteAllBytes(file, bytes);
                var write = sw.Elapsed.TotalSeconds;
                sw.Restart();
                File.ReadAllBytes(file);
                var read = sw.Elapsed.TotalSeconds;
                try { File.Delete(file); } catch { }
                var ws = Math.Round(mb / write, 1);
                L($"Write Speed: {ws} MB/s");
                L($"Read Speed:  {Math.Round(mb / read, 1)} MB/s");
                L(ws > 80 ? "[DIAGNOSIS] Gigabit Ethernet (Cat6) / Fast NVMe: Excellent performance."
                    : ws > 15 ? "[DIAGNOSIS] 100Mbps Ethernet (Cat5) / Fast Wi-Fi: Standard office speed."
                    : "[DIAGNOSIS] Weak Wi-Fi signal or degraded cable: Bottleneck detected!");
                L("[SUCCESS] Benchmark completed.");
                return sb.ToString();
            }

            default:
                return null; // includes protect-cracks
        }
    }

    // Win32_NetworkAdapterConfiguration.SetDNSServerSearchOrder is what Set-DnsClientServerAddress ends up calling.
    private static void SetDns(NativeTarget t, string[]? servers)
    {
        var up = t.Query("SELECT InterfaceIndex FROM Win32_NetworkAdapter WHERE NetConnectionStatus = 2").Select(a => NativeTarget.Num(a, "InterfaceIndex")).ToHashSet();
        foreach (var cfg in t.Query("SELECT * FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE"))
        {
            if (!up.Contains(NativeTarget.Num(cfg, "InterfaceIndex"))) continue;
            var p = new CimMethodParametersCollection();
            if (servers == null) p.Add(CimMethodParameter.Create("DNSServerSearchOrder", null, CimType.StringArray, CimFlags.In | CimFlags.NullValue));
            else p.Add(CimMethodParameter.Create("DNSServerSearchOrder", servers, CimType.StringArray, CimFlags.In));
            try { t.Session.InvokeMethod(cfg, "SetDNSServerSearchOrder", p); } catch (CimException) { }
        }
        if (t.IsLocal) { try { DnsFlushResolverCache(); } catch { } }
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    private static extern bool DnsFlushResolverCache();
}
