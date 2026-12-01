using System.Runtime.InteropServices;
using Microsoft.Management.Infrastructure;

namespace RemoteWinDoctor.Services;

/// <summary>
/// One managed PC (this one or a remote one) reached only through documented Windows APIs:
/// CIM/WMI for queries, services and the registry (StdRegProv), and the C$ admin share
/// (WNetAddConnection2) for file work. No powershell.exe, no temp scripts.
/// </summary>
public sealed class NativeTarget : IDisposable
{
    private const uint HKLM = 0x80000002;
    public const string Cimv2 = @"root\cimv2";

    private readonly string? _ip;
    private readonly string _user;
    private string? _shareRoot;     // \\ip\C$ once connected
    public bool IsLocal { get; }
    public CimSession Session { get; }

    public NativeTarget(string? ip, string? user, string? pass)
    {
        _ip = ip?.Trim();
        _user = user ?? "";
        IsLocal = PowerShellExecutor.IsLocalTarget(ip);
        Session = CimSessionFactory.Create(ip, user, pass);
        if (!IsLocal) _password = pass;
    }

    private readonly string? _password;

    public void Dispose()
    {
        Session.Dispose();
        if (_shareRoot != null) { try { WNetCancelConnection2(_shareRoot, 0, true); } catch { } }
    }

    // ---------------- CIM ----------------

    public List<CimInstance> Query(string ns, string wql)
    {
        try { return Session.QueryInstances(ns, "WQL", wql).ToList(); }
        catch (CimException) { return new List<CimInstance>(); }
    }

    public List<CimInstance> Query(string wql) => Query(Cimv2, wql);

    public static string Str(CimInstance i, string p) => i.CimInstanceProperties[p]?.Value?.ToString() ?? "";

    public static double Num(CimInstance i, string p)
    {
        var v = i.CimInstanceProperties[p]?.Value;
        return v == null ? 0 : v is char c ? c : Convert.ToDouble(v);
    }

    /// <summary>Account name for a SID ("DOMAIN\name"), or the SID itself when it can't be resolved.</summary>
    public string AccountForSid(string sid)
    {
        var w = Query($"SELECT AccountName, ReferencedDomainName FROM Win32_SID WHERE SID = '{sid}'").FirstOrDefault();
        if (w != null && Str(w, "AccountName").Length > 0) return $"{Str(w, "ReferencedDomainName")}\\{Str(w, "AccountName")}";
        if (IsLocal)
        {
            try { return new System.Security.Principal.SecurityIdentifier(sid).Translate(typeof(System.Security.Principal.NTAccount)).Value; } catch { }
        }
        // Remote: Win32_SID often returns nothing; the profile folder name ("C:\Users\name") is a reliable stand-in
        var profile = GetString($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}", "ProfileImagePath");
        if (!string.IsNullOrEmpty(profile))
        {
            var leaf = profile.TrimEnd('\\');
            leaf = leaf[(leaf.LastIndexOf('\\') + 1)..];
            if (leaf.Length > 0) return leaf;
        }
        return sid;
    }

    public string ComputerName => Query("SELECT Name FROM Win32_ComputerSystem").Select(c => Str(c, "Name")).FirstOrDefault() ?? (_ip ?? Environment.MachineName);

    // ---------------- Registry (StdRegProv: no Remote Registry service needed) ----------------

    private CimMethodResult? Reg(string method, string key, string? value, params CimMethodParameter[] extra)
    {
        var p = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("hDefKey", HKLM, CimType.UInt32, CimFlags.In),
            CimMethodParameter.Create("sSubKeyName", key, CimType.String, CimFlags.In)
        };
        if (value != null) p.Add(CimMethodParameter.Create("sValueName", value, CimType.String, CimFlags.In));
        foreach (var e in extra) p.Add(e);
        try
        {
            var r = Session.InvokeMethod(Cimv2, "StdRegProv", method, p);
            return r.ReturnValue?.Value is uint rv && rv == 0 ? r : null;
        }
        catch (CimException) { return null; }
    }

    public int? GetDword(string key, string name)
    {
        var v = Reg("GetDWORDValue", key, name)?.OutParameters["uValue"]?.Value;
        return v == null ? null : Convert.ToInt32(v);
    }

    public string? GetString(string key, string name)
        => Reg("GetStringValue", key, name)?.OutParameters["sValue"]?.Value as string;

    public bool SetDword(string key, string name, int value)
        => Reg("SetDWORDValue", key, name, CimMethodParameter.Create("uValue", (uint)value, CimType.UInt32, CimFlags.In)) != null;

    public string[] SubKeys(string key)
        => Reg("EnumKey", key, null)?.OutParameters["sNames"]?.Value as string[] ?? Array.Empty<string>();

    // ---------------- Services (Win32_Service) ----------------

    public CimInstance? Service(string name) => Query($"SELECT * FROM Win32_Service WHERE Name = '{name}'").FirstOrDefault();

    public bool StopService(string name) => ServiceCall(name, "StopService");
    public bool StartService(string name) => ServiceCall(name, "StartService");

    public bool SetServiceStartMode(string name, string mode) // Automatic | Manual | Disabled
    {
        var svc = Service(name);
        if (svc == null) return false;
        var p = new CimMethodParametersCollection { CimMethodParameter.Create("StartMode", mode, CimType.String, CimFlags.In) };
        try { return Session.InvokeMethod(svc, "ChangeStartMode", p).ReturnValue?.Value is uint rv && rv == 0; }
        catch (CimException) { return false; }
    }

    private bool ServiceCall(string name, string method)
    {
        var svc = Service(name);
        if (svc == null) return false;
        try { return Session.InvokeMethod(svc, method, null).ReturnValue?.Value is uint rv && (rv == 0 || rv == 10 || rv == 5); } // 10 = already running, 5 = already stopped/not accepting
        catch (CimException) { return false; }
    }

    // ---------------- Files (local path, or \\ip\C$ via the admin share) ----------------

    /// <summary>Maps "C:\Windows\Temp" to a path reachable from this PC.</summary>
    public string FilePath(string windowsPath)
    {
        if (IsLocal) return windowsPath;
        var drive = windowsPath[0];
        var root = $@"\\{_ip}\{drive}$";
        if (_shareRoot == null || !_shareRoot.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            var nr = new NETRESOURCE { dwType = 1, lpRemoteName = root };
            int rc = WNetAddConnection2(ref nr, _password, _user, 0);
            if (rc != 0 && rc != 1219) throw new IOException($"Cannot open the admin share {root} (error {rc}). File & Printer Sharing and the C$ share must be reachable.");
            _shareRoot = root;
        }
        return root + windowsPath[2..];
    }

    public double DirSizeMB(string windowsPath)
    {
        try
        {
            var path = FilePath(windowsPath);
            if (!Directory.Exists(path)) return 0;
            long sum = 0;
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }))
            {
                try { sum += f.Length; } catch { }
            }
            return Math.Round(sum / 1048576.0, 1);
        }
        catch (IOException) { return 0; }
    }

    /// <summary>Deletes everything inside a folder, skipping what is in use. Returns deleted file count.</summary>
    public int ClearDirectory(string windowsPath)
    {
        int n = 0;
        try
        {
            var path = FilePath(windowsPath);
            if (!Directory.Exists(path)) return 0;
            var dir = new DirectoryInfo(path);
            foreach (var f in dir.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }))
            {
                try { f.Attributes = FileAttributes.Normal; f.Delete(); n++; } catch { }
            }
            foreach (var d in dir.EnumerateDirectories("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).OrderByDescending(d => d.FullName.Length))
            {
                try { d.Delete(false); } catch { }
            }
        }
        catch (IOException) { }
        return n;
    }

    /// <summary>The temp folder of the account used to connect (what $env:TEMP meant in the old scripts).</summary>
    public string UserTempPath()
    {
        if (IsLocal) return Path.GetTempPath().TrimEnd('\\');
        var name = _user.Contains('\\') ? _user[(_user.IndexOf('\\') + 1)..] : _user;
        return $@"C:\Users\{name}\AppData\Local\Temp";
    }

    // ---------------- Win32 ----------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCE
    {
        public int dwScope, dwType, dwDisplayType, dwUsage;
        public string? lpLocalName, lpRemoteName, lpComment, lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NETRESOURCE nr, string? password, string? user, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(string name, int flags, bool force);
}
