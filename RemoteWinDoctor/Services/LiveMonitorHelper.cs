using System.Text.Json;

namespace RemoteWinDoctor.Services;

public class LiveProcess
{
    public string N { get; set; } = "";
    public double C { get; set; }
}

public class LiveSample
{
    public double Cpu { get; set; }
    public double Ram { get; set; }
    public double Disk { get; set; }
    public List<LiveProcess> Top { get; set; } = new();
}

public static class LiveMonitorHelper
{
    /// <summary>
    /// Emits one compact JSON line per interval until the process is killed.
    /// Uses Win32_PerfFormattedData_* CIM classes rather than Get-Counter, whose counter
    /// paths are translated on non-English Windows.
    /// </summary>
    // The CIM queries themselves take ~1s, so a 1s sleep yields roughly one sample every 2s.
    public static string GetSamplingScript(int intervalSeconds = 1)
    {
        return @"
$ErrorActionPreference = 'SilentlyContinue'
$lp = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors
if (-not $lp) { $lp = 1 }
while ($true) {
    $cpu = (Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter ""Name='_Total'"").PercentProcessorTime
    $os = Get-CimInstance Win32_OperatingSystem -Property FreePhysicalMemory, TotalVisibleMemorySize
    $ram = [math]::Round((1 - $os.FreePhysicalMemory / $os.TotalVisibleMemorySize) * 100, 1)
    $d = Get-CimInstance Win32_PerfFormattedData_PerfDisk_PhysicalDisk -Filter ""Name='_Total'""
    $disk = [math]::Max(0, [math]::Min(100, 100 - $d.PercentIdleTime))
    # Instances of one app appear as name, name#1, name#2...; sum them per app
    $top = @(Get-CimInstance Win32_PerfFormattedData_PerfProc_Process -Filter 'PercentProcessorTime > 0' -Property Name, PercentProcessorTime |
        Where-Object { $_.Name -ne '_Total' -and $_.Name -ne 'Idle' } |
        Group-Object { $_.Name -replace '#\d+$', '' } |
        ForEach-Object { @{ n = $_.Name; c = [math]::Round(($_.Group | Measure-Object PercentProcessorTime -Sum).Sum / $lp, 0) } } |
        Sort-Object { $_.c } -Descending | Select-Object -First 3)
    [PSCustomObject]@{ cpu = $cpu; ram = $ram; disk = $disk; top = $top } | ConvertTo-Json -Compress -Depth 3
    Start-Sleep -Seconds " + intervalSeconds + @"
}
";
    }

    /// <summary>
    /// Native sampling loop over one CIM session (no powershell.exe). Emits the same compact JSON
    /// lines as the script, so Parse() and the UI stay unchanged. Dispose to stop.
    /// </summary>
    public static IDisposable StartNative(string? ip, string? user, string? pass, Action<string> onLine, Action<string> onError, Action onExit, int intervalSeconds = 1)
    {
        var cts = new CancellationTokenSource();
        var stream = new NativeLiveStream(cts);
        stream.Task = Task.Run(() =>
        {
            try
            {
                using var t = new NativeTarget(ip, user, pass);
                var lp = (int)(t.Query("SELECT NumberOfLogicalProcessors FROM Win32_ComputerSystem").Select(c => NativeTarget.Num(c, "NumberOfLogicalProcessors")).FirstOrDefault());
                if (lp < 1) lp = 1;
                while (!cts.IsCancellationRequested)
                {
                    var cpu = t.Query("SELECT PercentProcessorTime FROM Win32_PerfFormattedData_PerfOS_Processor WHERE Name = '_Total'").Select(c => NativeTarget.Num(c, "PercentProcessorTime")).FirstOrDefault();
                    var os = t.Query("SELECT FreePhysicalMemory, TotalVisibleMemorySize FROM Win32_OperatingSystem").FirstOrDefault();
                    var ram = os == null ? 0 : Math.Round((1 - NativeTarget.Num(os, "FreePhysicalMemory") / NativeTarget.Num(os, "TotalVisibleMemorySize")) * 100, 1);
                    var idle = t.Query("SELECT PercentIdleTime FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk WHERE Name = '_Total'").Select(c => NativeTarget.Num(c, "PercentIdleTime")).FirstOrDefault();
                    var disk = Math.Max(0, Math.Min(100, 100 - idle));
                    // Instances of one app appear as name, name#1, name#2...; sum them per app
                    var top = t.Query("SELECT Name, PercentProcessorTime FROM Win32_PerfFormattedData_PerfProc_Process WHERE PercentProcessorTime > 0")
                        .Select(c => (Name: System.Text.RegularExpressions.Regex.Replace(NativeTarget.Str(c, "Name"), @"#\d+$", ""), Cpu: NativeTarget.Num(c, "PercentProcessorTime")))
                        .Where(c => c.Name != "_Total" && c.Name != "Idle")
                        .GroupBy(c => c.Name)
                        .Select(g => new { n = g.Key, c = Math.Round(g.Sum(x => x.Cpu) / lp, 0) })
                        .OrderByDescending(x => x.c).Take(3).ToList();
                    onLine(JsonSerializer.Serialize(new { cpu, ram, disk, top }));
                    cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(intervalSeconds));
                }
            }
            catch (Exception ex) { if (!cts.IsCancellationRequested) onError(ex.Message); }
            finally { onExit(); }
        });
        return stream;
    }

    private sealed class NativeLiveStream : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        public Task? Task;
        public NativeLiveStream(CancellationTokenSource cts) => _cts = cts;
        public void Dispose() => _cts.Cancel();
    }

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public static LiveSample? Parse(string line)
    {
        var start = line.IndexOf('{');
        if (start < 0) return null;
        try
        {
            return JsonSerializer.Deserialize<LiveSample>(line[start..], Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
