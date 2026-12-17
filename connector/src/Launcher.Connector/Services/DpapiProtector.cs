using System.Security.Cryptography;
using System.Text;
using Launcher.Connector.Core.Local;

namespace Launcher.Connector.Services;

/// <summary>
/// Password delle connessioni locali cifrate con DPAPI di Windows, legate all'utente di Windows: copiato
/// su un altro PC o in un altro profilo, il file non le rivela. Il contesto (l'Id della connessione) entra
/// come entropia aggiuntiva, così il testo cifrato non si può spostare su un'altra connessione.
/// DPAPI non protegge da un programma che gira come lo stesso utente: per questo l'amministratore può
/// vietare il salvataggio delle password (criterio LocalPasswords = 0).
/// </summary>
public sealed class DpapiProtector : ISecretProtector
{
    private const string Purpose = "HuduLauncher.LocalConnections.v1|";

    public string Prefix => "dpapi1:";

    public string Protect(string secret, string context)
    {
        var data = Encoding.UTF8.GetBytes(secret);
        try
        {
            return Prefix + Convert.ToBase64String(ProtectedData.Protect(data, Entropy(context), DataProtectionScope.CurrentUser));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    public string? Unprotect(string protectedText, string context)
    {
        if (!protectedText.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        byte[]? data = null;
        try
        {
            data = ProtectedData.Unprotect(Convert.FromBase64String(protectedText[Prefix.Length..]), Entropy(context), DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
        finally
        {
            if (data is not null)
            {
                CryptographicOperations.ZeroMemory(data);
            }
        }
    }

    private static byte[] Entropy(string context) => Encoding.UTF8.GetBytes(Purpose + context);
}
