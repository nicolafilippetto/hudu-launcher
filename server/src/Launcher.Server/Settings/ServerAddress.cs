namespace Launcher.Server.Settings;

/// <summary>
/// Le chiavi salvate (Hudu, RustDesk) valgono per il server con cui sono state inserite: se cambia l'indirizzo
/// vanno riscritte. Altrimenti basterebbe indicare un altro server per farsi mandare la chiave, che il portale
/// non mostra mai.
/// </summary>
public static class ServerAddress
{
    /// <summary>true se i due indirizzi portano allo stesso server: schema, nome e porta (il percorso non conta).</summary>
    public static bool IsSameServer(string? saved, string? updated) =>
        Uri.TryCreate(saved?.Trim(), UriKind.Absolute, out var first)
        && Uri.TryCreate(updated?.Trim(), UriKind.Absolute, out var second)
        && Uri.Compare(first, second, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
}
