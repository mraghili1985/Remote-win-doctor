
namespace RemoteWinDoctor.Services;

/// <summary>
/// Bootstraps the one-time prerequisites for remote management between two machines.
/// Nothing here starts powershell.exe: the host side runs natively (service control API plus the
/// built-in winrm tool), and the target-side .bat only uses sc, winrm and netsh. The target can
/// only ever be scripted as a file the operator carries over and runs locally as Administrator,
/// since no remote channel exists there yet.
/// </summary>
public static class RemoteSetupHelper
{
    /// <summary>Native source-PC setup. Returns (success, log text).</summary>
    public static (bool Ok, string Log) RunSourceSetupNative()
    {
        var log = new System.Text.StringBuilder();
        try
        {
            using var t = new NativeTarget(null, null, null);
            log.AppendLine("STEP 1: Starting WinRM management service...");
            t.SetServiceStartMode("WinRM", "Automatic");
            if (!t.StartService("WinRM"))
            {
                log.AppendLine("[ERR] Could not start WinRM (administrator rights required).");
                return (false, log.ToString());
            }
            log.AppendLine("[OK] WinRM service is running.");

            log.AppendLine("STEP 2: Trusting local-network hosts for outgoing remote connections...");
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c winrm set winrm/config/client @{TrustedHosts=\"*\"}")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(20000);
            if (p.ExitCode != 0)
            {
                log.AppendLine("[ERR] " + err.Result.Trim());
                return (false, log.ToString());
            }
            log.AppendLine("[OK] TrustedHosts set to *.");
            log.AppendLine("Source machine is ready to connect to remote targets.");
            return (true, log.ToString());
        }
        catch (Exception ex)
        {
            log.AppendLine("[ERR] " + ex.Message);
            return (false, log.ToString());
        }
    }

    public static string GetTargetSetupScriptContent()
    {
        return @"@echo off
title RemoteWinDoctor - Target Machine Setup
echo ============================================================
echo   RemoteWinDoctor - Target Machine Remote-Access Setup
echo ============================================================
echo   Run this file as Administrator ONCE on the PC you want
echo   to manage remotely. It enables the Windows Remote
echo   Management (WinRM) service so RemoteWinDoctor on another
echo   PC can connect to this one. It uses only built-in Windows
echo   tools (sc, winrm, netsh); no PowerShell is started.
echo ============================================================
echo.

echo [1/3] Starting the WinRM service...
sc config WinRM start= auto >nul
net start WinRM >nul 2>&1

echo [2/3] Creating the WinRM listener...
call winrm quickconfig -quiet >nul 2>&1
rem quickconfig refuses to run while a network is set to Public; create the listener directly then
winrm enumerate winrm/config/listener 2>nul | find ""Transport = HTTP"" >nul || call winrm create winrm/config/Listener?Address=*+Transport=HTTP >nul 2>&1

echo [3/3] Allowing WinRM through the firewall (TCP 5985)...
netsh advfirewall firewall delete rule name=""RemoteWinDoctor WinRM"" >nul 2>&1
netsh advfirewall firewall add rule name=""RemoteWinDoctor WinRM"" dir=in action=allow protocol=TCP localport=5985 profile=any >nul

echo.
echo ============================================================
echo   This machine's local IPv4 address(es):
echo ============================================================
ipconfig | findstr /i ""IPv4""

echo.
echo ============================================================
echo   Setup finished. Write down the IP above plus this
echo   Windows account's username/password, and enter them
echo   into RemoteWinDoctor on the other PC.
echo   Note: features that still run PowerShell scripts on the
echo   target also need PowerShell Remoting; on Windows client
echo   editions that is enabled separately (Enable-PSRemoting).
echo ============================================================
pause
";
    }
}
