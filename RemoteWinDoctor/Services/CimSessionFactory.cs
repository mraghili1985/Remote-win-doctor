using System.Security;
using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;

namespace RemoteWinDoctor.Services;

/// <summary>
/// Opens a CIM session to this PC (in-process, no WinRM) or to a remote PC over WS-Man
/// with the supplied credentials. Replaces the "write a .ps1 + Invoke-Command" path for
/// read-only data collection: no powershell.exe process, no temp script, no env-var password.
/// </summary>
public static class CimSessionFactory
{
    public static CimSession Create(string? ip, string? username, string? password)
    {
        if (PowerShellExecutor.IsLocalTarget(ip))
            return CimSession.Create(null); // local: talks to WMI directly

        if (string.IsNullOrEmpty(password))
            throw new InvalidOperationException("No password entered for the remote PC.");

        string domain = ".";
        string user = username ?? "";
        var slash = user.IndexOf('\\');
        if (slash > 0) { domain = user[..slash]; user = user[(slash + 1)..]; }

        var secure = new SecureString();
        foreach (var c in password) secure.AppendChar(c);
        secure.MakeReadOnly();

        var options = new WSManSessionOptions();
        options.AddDestinationCredentials(
            new CimCredential(PasswordAuthenticationMechanism.Negotiate, domain, user, secure));
        options.Timeout = TimeSpan.FromSeconds(90); // slow queries such as the event log can take well over 30 s on older PCs
        return CimSession.Create(ip!.Trim(), options);
    }
}
