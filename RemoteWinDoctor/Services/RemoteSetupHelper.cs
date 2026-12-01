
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
sc query WinRM | find ""RUNNING"" >nul
if errorlevel 1 (echo   [ERR] WinRM service is not running. Run this file as Administrator.) else (echo   [OK] WinRM service is running.)

echo [2/3] Creating the WinRM listener...
call winrm quickconfig -quiet >nul 2>&1
rem quickconfig refuses to run while a network is set to Public; create the listener directly then
winrm enumerate winrm/config/listener 2>nul | find ""Transport = HTTP"" >nul || call winrm create winrm/config/Listener?Address=*+Transport=HTTP >nul 2>&1
winrm enumerate winrm/config/listener 2>nul | find ""Transport = HTTP"" >nul
if errorlevel 1 (echo   [ERR] No WinRM HTTP listener exists.) else (echo   [OK] WinRM HTTP listener exists.)

echo [3/3] Allowing WinRM through the firewall (TCP 5985)...
netsh advfirewall firewall delete rule name=""RemoteWinDoctor WinRM"" >nul 2>&1
netsh advfirewall firewall add rule name=""RemoteWinDoctor WinRM"" dir=in action=allow protocol=TCP localport=5985 profile=any >nul
if errorlevel 1 (echo   [ERR] Could not add the firewall rule for TCP 5985.) else (echo   [OK] TCP 5985 allowed in the firewall.)

reg query ""HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\NetworkList\Profiles"" /s /v Category 2>nul | find ""0x0"" >nul
if not errorlevel 1 echo   [NOTE] A network on this PC is set to PUBLIC. File sharing (Optional B) will not open for it; set the network to Private in Windows Settings first.
echo   [NOTE] To connect, use the built-in Administrator account (enable it with: net user administrator /active:yes and give it a password)
echo          or a local administrator plus Optional A below. A Microsoft-account login will not work.

echo.
echo [Optional A] Allow a NON-built-in local administrator account to manage this PC remotely?
echo   Sets LocalAccountTokenFilterPolicy=1. This weakens Windows' remote UAC filtering
echo   for local accounts. Skip it if you connect with the built-in Administrator
echo   account or a domain account.
choice /c YN /n /m ""Apply? [Y/N] ""
if errorlevel 2 goto skipA
reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v LocalAccountTokenFilterPolicy /t REG_DWORD /d 1 /f >nul
echo   [OK] LocalAccountTokenFilterPolicy=1 set. Undo: reg delete HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v LocalAccountTokenFilterPolicy /f
:skipA

echo.
echo [Optional B] Allow File and Printer Sharing (TCP 445, the C$ admin share) on PRIVATE networks only?
echo   Needed for file features (temp cleanup, folder sizes, .reg backups). Has no effect
echo   while this PC's network is set to Public; set it to Private first.
choice /c YN /n /m ""Apply? [Y/N] ""
if errorlevel 2 goto skipB
netsh advfirewall firewall set rule group=""@FirewallAPI.dll,-28502"" new enable=yes profile=private >nul 2>&1 || netsh advfirewall firewall set rule group=""File and Printer Sharing"" new enable=yes profile=private >nul
echo   [OK] File and Printer Sharing enabled for Private networks.
echo   Undo: netsh advfirewall firewall set rule group=""File and Printer Sharing"" new enable=no
:skipB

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
