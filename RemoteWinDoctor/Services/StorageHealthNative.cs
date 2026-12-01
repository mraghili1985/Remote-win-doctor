using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Management.Infrastructure;
using Microsoft.Win32.SafeHandles;

namespace RemoteWinDoctor.Services;

/// <summary>
/// In-process port of StorageHealthHelper.GetStorageScript(): the NVMe health log (IOCTL) and
/// ATA SMART tables (root\wmi) are read straight from this compiled app, so no PowerShell and no
/// runtime Add-Type compilation (a classic antivirus trigger). Local only: the IOCTL has to run
/// on the machine that owns the disk, so remote targets keep using the script.
/// </summary>
public static class StorageHealthNative
{
    private const string StorageNs = @"root\Microsoft\Windows\Storage";

    public static List<StorageDisk> Collect(NativeTarget t)
    {
        if (!t.IsLocal) throw new NotSupportedException("Native SMART reading is local-only.");
        bool isAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

        var diskDrives = t.Query("SELECT Index, PNPDeviceID FROM Win32_DiskDrive");
        var ataData = t.Query(@"root\wmi", "SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictData");
        var ataThr = t.Query(@"root\wmi", "SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictThresholds");
        var ataStatus = t.Query(@"root\wmi", "SELECT InstanceName, PredictFailure FROM MSStorageDriver_FailurePredictStatus");
        var cPart = t.Query(StorageNs, "SELECT DiskNumber FROM MSFT_Partition WHERE DriveLetter = 67").FirstOrDefault();
        int systemDisk = cPart == null ? -1 : (int)NativeTarget.Num(cPart, "DiskNumber");
        var volumes = t.Query(StorageNs, "SELECT DriveLetter, Size, SizeRemaining FROM MSFT_Volume");

        var result = new List<StorageDisk>();
        foreach (var pd in t.Query(StorageNs, "SELECT ObjectId, DeviceId, FriendlyName, BusType, MediaType, Size, HealthStatus FROM MSFT_PhysicalDisk")
                     .OrderBy(p => int.TryParse(NativeTarget.Str(p, "DeviceId"), out var n) ? n : 999))
        {
            int n = int.Parse(NativeTarget.Str(pd, "DeviceId"));
            var d = new StorageDisk
            {
                Number = n,
                Model = NativeTarget.Str(pd, "FriendlyName").Trim(),
                Bus = BusName(NativeTarget.Num(pd, "BusType")),
                Media = MediaName(NativeTarget.Num(pd, "MediaType")),
                SizeGB = Math.Round(NativeTarget.Num(pd, "Size") / (1024.0 * 1024 * 1024), 0),
                IsSystem = n == systemDisk,
                WindowsHealth = HealthName(NativeTarget.Num(pd, "HealthStatus"))
            };

            foreach (var p in t.Query(StorageNs, $"SELECT DriveLetter FROM MSFT_Partition WHERE DiskNumber = {n} AND DriveLetter <> 0"))
            {
                var letter = NativeTarget.Num(p, "DriveLetter");
                var v = volumes.FirstOrDefault(x => NativeTarget.Num(x, "DriveLetter") == letter);
                if (v == null) continue;
                d.Volumes.Add(new StorageVolume
                {
                    Letter = $"{(char)(int)letter}:",
                    SizeGB = Math.Round(NativeTarget.Num(v, "Size") / (1024.0 * 1024 * 1024), 1),
                    FreeGB = Math.Round(NativeTarget.Num(v, "SizeRemaining") / (1024.0 * 1024 * 1024), 1)
                });
            }

            if (!isAdmin) d.Notes.Add("SMART details need administrator rights. Run RemoteWinDoctor as administrator.");

            // ---- NVMe health log
            var log = isAdmin ? NvmeIoctl.ReadHealthLog(n) : null;
            if (log != null)
            {
                d.Source = "NVMe";
                int crit = log[0];
                d.TemperatureC = BitConverter.ToUInt16(log, 1) - 273;
                d.AvailableSpare = log[3]; int spareThr = log[4];
                int used = log[5];
                d.HealthPercent = Math.Max(0, 100 - used);
                d.WrittenTB = Math.Round(BitConverter.ToUInt64(log, 48) * 512000.0 / 1e12, 1);
                d.PowerCycles = (long)BitConverter.ToUInt64(log, 112);
                d.PowerOnHours = (long)BitConverter.ToUInt64(log, 128);
                d.UnsafeShutdowns = (long)BitConverter.ToUInt64(log, 144);
                d.MediaErrors = (long)BitConverter.ToUInt64(log, 160);
                if (crit != 0 || d.MediaErrors > 0 || (spareThr > 0 && d.AvailableSpare < spareThr)) d.Status = "Bad";
                else if (used >= 90 || d.TemperatureC >= 75) d.Status = "Caution";
                else d.Status = "Good";
                if (crit != 0) d.Notes.Add($"The drive reports a critical warning (code {crit}).");
                if (d.MediaErrors > 0) d.Notes.Add($"{d.MediaErrors} media errors: data on this drive is at risk; back it up.");
                if (used >= 90) d.Notes.Add("Rated write life is almost used up.");
            }

            // ---- ATA SMART table
            if (d.Source == "None" && isAdmin)
            {
                var pnp = diskDrives.Where(x => (int)NativeTarget.Num(x, "Index") == n).Select(x => NativeTarget.Str(x, "PNPDeviceID")).FirstOrDefault();
                bool Match(CimInstance i) => !string.IsNullOrEmpty(pnp) && System.Text.RegularExpressions.Regex.Replace(NativeTarget.Str(i, "InstanceName"), @"_\d+$", "") == pnp;
                var data = ataData.FirstOrDefault(Match);
                if (data != null)
                {
                    d.Source = "ATA";
                    var thr = ataThr.FirstOrDefault(Match);
                    bool predict = ataStatus.FirstOrDefault(Match)?.CimInstanceProperties["PredictFailure"]?.Value is true;
                    var vs = (byte[])data.CimInstanceProperties["VendorSpecific"].Value;
                    var tv = thr?.CimInstanceProperties["VendorSpecific"]?.Value as byte[];
                    var attrs = new Dictionary<int, (int Current, ulong Raw, int Raw0)>();
                    var below = new List<int>();
                    for (int i = 2; i + 12 <= vs.Length; i += 12)
                    {
                        int id = vs[i]; if (id == 0) continue;
                        ulong raw = 0; for (int k = 5; k >= 0; k--) raw = raw * 256 + vs[i + 5 + k];
                        attrs[id] = (vs[i + 3], raw, vs[i + 5]);
                        if (tv != null)
                            for (int j = 2; j + 12 <= tv.Length; j += 12)
                                if (tv[j] == id && tv[j + 1] > 0 && vs[i + 3] > 0 && vs[i + 3] <= tv[j + 1]) below.Add(id);
                    }
                    long Low32(int a) => (long)(attrs[a].Raw & 0xFFFFFFFF);
                    if (attrs.ContainsKey(9)) d.PowerOnHours = Low32(9);
                    if (attrs.ContainsKey(12)) d.PowerCycles = (long)attrs[12].Raw;
                    foreach (var tmp in new[] { 194, 190 })
                        if (attrs.TryGetValue(tmp, out var a) && a.Raw0 > 0 && a.Raw0 < 100) { d.TemperatureC = a.Raw0; break; }
                    if (attrs.ContainsKey(5)) d.Reallocated = Low32(5);
                    if (attrs.ContainsKey(197)) d.Pending = Low32(197);
                    if (attrs.ContainsKey(198)) d.Uncorrectable = Low32(198);
                    if (attrs.ContainsKey(192)) d.UnsafeShutdowns = Low32(192);
                    if (d.Media != "HDD")
                    {
                        foreach (var l in new[] { 231, 233, 177, 202, 169 })
                            if (attrs.TryGetValue(l, out var a) && a.Current <= 100) { d.HealthPercent = a.Current; break; }
                        if (attrs.ContainsKey(241)) d.WrittenTB = Math.Round(attrs[241].Raw * 512.0 / 1e12, 1);
                    }
                    if (predict || below.Count > 0) d.Status = "Bad";
                    else if (d.Reallocated > 0 || d.Pending > 0 || d.Uncorrectable > 0) d.Status = "Caution";
                    else d.Status = "Good";
                    if (predict) d.Notes.Add("The drive predicts its own failure. Back up the data and replace it.");
                    if (below.Count > 0) d.Notes.Add($"SMART attribute(s) {string.Join(", ", below)} are below the failure threshold.");
                    if (d.Pending > 0) d.Notes.Add($"{d.Pending} sectors are waiting to be remapped (unstable sectors).");
                    if (d.Reallocated > 0) d.Notes.Add($"{d.Reallocated} bad sectors have already been replaced.");
                    if (d.Uncorrectable > 0) d.Notes.Add($"{d.Uncorrectable} sectors could not be read at all.");
                }
            }

            // ---- Fallback: Windows reliability counters, only values that look real
            if (d.Source == "None")
            {
                var oid = NativeTarget.Str(pd, "ObjectId").Replace("\\", "\\\\").Replace("\"", "\\\"");
                var c = t.Query(StorageNs, $"ASSOCIATORS OF {{MSFT_PhysicalDisk.ObjectId=\"{oid}\"}} WHERE ResultClass = MSFT_StorageReliabilityCounter").FirstOrDefault();
                if (c != null)
                {
                    if (NativeTarget.Num(c, "PowerOnHours") > 0) { d.PowerOnHours = (long)NativeTarget.Num(c, "PowerOnHours"); d.Source = "Windows"; }
                    var temp = NativeTarget.Num(c, "Temperature");
                    if (temp >= 10 && temp < 100) { d.TemperatureC = (int)temp; d.Source = "Windows"; }
                    if (NativeTarget.Num(c, "StartStopCycleCount") > 0) d.PowerCycles = (long)NativeTarget.Num(c, "StartStopCycleCount");
                }
                if (isAdmin)
                {
                    if (d.Bus == "RAID") d.Notes.Add("This drive sits behind a RAID/Intel RST controller, which hides SMART data from Windows.");
                    else if (d.Bus == "USB") d.Notes.Add("USB enclosures usually do not pass SMART data through.");
                    else d.Notes.Add("The drive did not return SMART data.");
                }
                if (d.WindowsHealth == "Unhealthy") d.Status = "Bad"; else if (d.WindowsHealth == "Warning") d.Status = "Caution";
            }
            result.Add(d);
        }
        return result;
    }

    private static string MediaName(double v) => v switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "Unspecified" };
    private static string HealthName(double v) => v switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => "Unknown" };
    private static string BusName(double v) => v switch
    {
        3 => "ATA", 7 => "USB", 8 => "RAID", 10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC", 16 => "Storage Spaces", 17 => "NVMe", _ => v.ToString()
    };

    private static class NvmeIoctl
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr overlapped);

        private static void Put(byte[] b, int o, int v) => BitConverter.GetBytes(v).CopyTo(b, o);

        /// <summary>NVMe SMART / Health Information log (log page 0x02), 512 bytes, or null.</summary>
        public static byte[]? ReadHealthLog(int disk)
        {
            string path = @"\\.\PhysicalDrive" + disk;
            var h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid) h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid) return null;
            using (h)
            {
                // StorageDeviceProtocolSpecificProperty (50), then StorageAdapterProtocolSpecificProperty (49)
                foreach (int prop in new[] { 50, 49 })
                {
                    var buf = new byte[8 + 40 + 512];
                    Put(buf, 0, prop);   // PropertyId; QueryType 0 = standard
                    Put(buf, 8, 3);      // ProtocolType = NVMe
                    Put(buf, 12, 2);     // DataType = log page
                    Put(buf, 16, 2);     // log page 0x02
                    Put(buf, 24, 40);    // data offset (after STORAGE_PROTOCOL_SPECIFIC_DATA)
                    Put(buf, 28, 512);   // data length
                    if (!DeviceIoControl(h, 0x2D1400, buf, buf.Length, buf, buf.Length, out _, IntPtr.Zero)) continue;
                    int off = BitConverter.ToInt32(buf, 8 + 16);
                    if (off <= 0 || 8 + off + 512 > buf.Length) continue;
                    var log = new byte[512];
                    Array.Copy(buf, 8 + off, log, 0, 512);
                    if (log.Any(x => x != 0)) return log;
                }
            }
            return null;
        }
    }
}
