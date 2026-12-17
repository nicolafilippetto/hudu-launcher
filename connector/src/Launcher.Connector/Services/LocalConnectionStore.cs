using System.Text.Json;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Local;

namespace Launcher.Connector.Services;

/// <summary>
/// Le connessioni locali del tecnico in memoria, salvate nel file a ogni modifica. Un file di un Launcher più
/// recente si usa ma non si modifica; i problemi di lettura finiscono nel registro e in <see cref="Problem"/>.
/// </summary>
public sealed class LocalConnectionStore(string path, ISecretProtector protector)
{
    public LocalConnectionBook Book { get; private set; } = LocalConnectionBook.Empty;

    public bool ReadOnly { get; private set; }

    /// <summary>Problema della lettura da mostrare una volta al tecnico (file rovinato, recuperato…).</summary>
    public string? Problem { get; private set; }

    public ISecretProtector Protector => protector;

    public event Action? Changed;

    public void Load()
    {
        try
        {
            var result = LocalConnectionFile.Load(path, protector.Prefix);
            Book = result.Book;
            ReadOnly = result.ReadOnly;
            Problem = result.Problem;
            foreach (var warning in result.Warnings)
            {
                Log.Warn("Connessioni locali: " + warning);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Senza file leggibile non si salva niente, per non sovrascriverlo.
            Log.Error("Connessioni locali non leggibili", ex);
            Book = LocalConnectionBook.Empty;
            ReadOnly = true;
            Problem = "Il file delle connessioni locali non si legge: " + ex.Message;
        }

        if (Problem is not null)
        {
            Log.Warn("Connessioni locali: " + Problem);
        }

        Changed?.Invoke();
    }

    /// <summary>Applica una modifica e salva; eccezione con un messaggio da mostrare se non si può.</summary>
    public void Update(Func<LocalConnectionBook, LocalConnectionBook> change)
    {
        if (ReadOnly)
        {
            throw new InvalidOperationException(Problem ?? "Le connessioni locali sono in sola lettura.");
        }

        var updated = change(Book);
        if (ReferenceEquals(updated, Book))
        {
            return;
        }

        try
        {
            LocalConnectionFile.Save(path, updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Error("Connessioni locali non salvate", ex);
            throw new InvalidOperationException("Connessioni non salvate: " + ex.Message, ex);
        }

        Book = updated;
        Changed?.Invoke();
    }

    /// <summary>Password salvata della connessione, decifrata; null se non c'è o se non si può decifrare.</summary>
    public string? PasswordOf(LocalConnection connection, out bool unreadable)
    {
        unreadable = false;
        if (connection.Password is not { Length: > 0 } stored)
        {
            return null;
        }

        var password = protector.Unprotect(stored, connection.Id.ToString());
        unreadable = password is null;
        return password;
    }

    /// <summary>La connessione pronta per una scheda, con la password decifrata se c'è.</summary>
    public ConnectionInfo ToConnectionInfo(LocalConnection connection, out bool passwordUnreadable)
    {
        var password = PasswordOf(connection, out passwordUnreadable);
        return connection.ToConnectionInfo(password, Book.PathOf(connection.FolderId));
    }
}
