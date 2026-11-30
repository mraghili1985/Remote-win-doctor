using System.Text;
using Microsoft.Management.Infrastructure;

namespace RemoteWinDoctor.Services;

/// <summary>
/// Registry access for any hive through WMI's StdRegProv, so it works on this PC and on remote PCs
/// without the Remote Registry service. Paths use the long hive names ("HKEY_USERS\S-1-5-21-...\Software\...").
/// </summary>
public sealed class NativeRegistry
{
    private const string Ns = @"root\cimv2";
    private readonly CimSession _s;

    public NativeRegistry(CimSession session) => _s = session;

    private static (uint Hive, string HiveName, string Sub) Split(string path)
    {
        var i = path.IndexOf('\\');
        var name = i < 0 ? path : path[..i];
        var sub = i < 0 ? "" : path[(i + 1)..];
        uint hive = name.ToUpperInvariant() switch
        {
            "HKEY_LOCAL_MACHINE" => 0x80000002,
            "HKEY_USERS" => 0x80000003,
            "HKEY_CURRENT_USER" => 0x80000001,
            "HKEY_CLASSES_ROOT" => 0x80000000,
            _ => throw new ArgumentException("Unknown hive in " + path)
        };
        return (hive, name, sub);
    }

    private CimMethodResult? Call(string method, string path, string? value = null, params CimMethodParameter[] extra)
    {
        var (hive, _, sub) = Split(path);
        var p = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("hDefKey", hive, CimType.UInt32, CimFlags.In),
            CimMethodParameter.Create("sSubKeyName", sub, CimType.String, CimFlags.In)
        };
        if (value != null) p.Add(CimMethodParameter.Create("sValueName", value, CimType.String, CimFlags.In));
        foreach (var e in extra) p.Add(e);
        try
        {
            var r = _s.InvokeMethod(Ns, "StdRegProv", method, p);
            return r.ReturnValue?.Value is uint rv && rv == 0 ? r : null;
        }
        catch (CimException) { return null; }
    }

    public string[] SubKeys(string path) => Call("EnumKey", path)?.OutParameters["sNames"]?.Value as string[] ?? Array.Empty<string>();

    public bool HasKey(string path)
    {
        var (_, _, sub) = Split(path);
        if (sub.Length == 0) return true;
        var i = sub.LastIndexOf('\\');
        var parent = i < 0 ? path[..path.IndexOf('\\')] : path[..(path.Length - (sub.Length - i))];
        var leaf = i < 0 ? sub : sub[(i + 1)..];
        return SubKeys(parent).Any(k => k.Equals(leaf, StringComparison.OrdinalIgnoreCase));
    }

    public (string Name, int Type)[] Values(string path)
    {
        var r = Call("EnumValues", path);
        var names = r?.OutParameters["sNames"]?.Value as string[];
        var types = r?.OutParameters["Types"]?.Value as int[];
        if (names == null || types == null) return Array.Empty<(string, int)>();
        return names.Select((n, i) => (n, types[i])).ToArray();
    }

    /// <summary>Reads a value of any type (strings come back as text, DWORD as int, multi-strings as string[]), or null.</summary>
    public object? Get(string path, string name)
    {
        var t = Values(path).Where(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(v => (int?)v.Type).FirstOrDefault();
        if (t == null && name.Length > 0) return null;
        switch (t)
        {
            case 4: { var v = Call("GetDWORDValue", path, name)?.OutParameters["uValue"]?.Value; return v == null ? null : Convert.ToInt32(v); }
            case 7: return Call("GetMultiStringValue", path, name)?.OutParameters["sValue"]?.Value as string[];
            case 2: return Call("GetExpandedStringValue", path, name)?.OutParameters["sValue"]?.Value as string;
            case 3: return Call("GetBinaryValue", path, name)?.OutParameters["uValue"]?.Value as byte[];
            default: return Call("GetStringValue", path, name)?.OutParameters["sValue"]?.Value as string; // includes the (Default) value
        }
    }

    public string? GetString(string path, string name) => Get(path, name) as string;
    public int? GetInt(string path, string name) => Get(path, name) as int?;

    public bool CreateKey(string path) => Call("CreateKey", path) != null;

    public bool SetString(string path, string name, string value)
    {
        CreateKey(path);
        return Call("SetStringValue", path, name, CimMethodParameter.Create("sValue", value, CimType.String, CimFlags.In)) != null;
    }

    public bool SetDword(string path, string name, int value)
    {
        CreateKey(path);
        return Call("SetDWORDValue", path, name, CimMethodParameter.Create("uValue", (uint)value, CimType.UInt32, CimFlags.In)) != null;
    }

    public bool SetBinary(string path, string name, byte[] data)
    {
        CreateKey(path);
        return Call("SetBinaryValue", path, name, CimMethodParameter.Create("uValue", data, CimType.UInt8Array, CimFlags.In)) != null;
    }

    public bool DeleteValue(string path, string name) => Call("DeleteValue", path, name) != null;

    public bool DeleteKeyRecursive(string path)
    {
        foreach (var sub in SubKeys(path)) DeleteKeyRecursive(path + "\\" + sub);
        return Call("DeleteKey", path) != null;
    }

    // ---------------- .reg export (the undo backup the old script made with reg.exe) ----------------

    public string ExportReg(string path)
    {
        var sb = new StringBuilder("Windows Registry Editor Version 5.00\r\n");
        ExportKey(path, sb);
        return sb.ToString();
    }

    private void ExportKey(string path, StringBuilder sb)
    {
        sb.Append("\r\n[").Append(path).Append("]\r\n");
        var values = Values(path).ToList();
        // EnumValues does not list the (Default) value; read it directly so the backup is complete
        if (!values.Any(v => v.Name.Length == 0) && Get(path, "") is string def)
            sb.Append("@=\"").Append(Esc(def)).Append("\"\r\n");
        foreach (var (name, type) in values)
        {
            var label = name.Length == 0 ? "@" : "\"" + Esc(name) + "\"";
            var v = Get(path, name);
            switch (v)
            {
                case int d when type == 4: sb.Append(label).Append("=dword:").Append(((uint)d).ToString("x8")).Append("\r\n"); break;
                case string s when type == 1: sb.Append(label).Append("=\"").Append(Esc(s)).Append("\"\r\n"); break;
                case string s: Hex(sb, label, 2, Encoding.Unicode.GetBytes(s + "\0")); break;
                case string[] m: Hex(sb, label, 7, Encoding.Unicode.GetBytes(string.Join("\0", m) + "\0\0")); break;
                case byte[] b: Hex(sb, label, type, b); break;
            }
        }
        foreach (var sub in SubKeys(path)) ExportKey(path + "\\" + sub, sb);
    }

    private static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static void Hex(StringBuilder sb, string label, int type, byte[] data)
    {
        sb.Append(label).Append("=hex").Append(type == 3 ? "" : $"({type:x})").Append(':').Append(string.Join(",", data.Select(b => b.ToString("x2")))).Append("\r\n");
    }
}
