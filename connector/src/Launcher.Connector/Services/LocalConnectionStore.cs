using System.Text.Json;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Local;

namespace Launcher.Connector.Services;

/// <summary>
/// Le connessioni locali del tecnico in memoria, salvate nel file a ogni modifica. Un file di un Launcher più
/// recente si usa ma non si modifica; i problemi di lettura finiscono nel registro e in <see cref="Problem"/>.
/// </summary>
public sealed class LocalConnectionStore(string path, LocalSecrets secrets)
{
    public LocalConnectionBook Book { get; private set; } = LocalConnectionBook.Empty;

    public bool ReadOnly { get; private set; }

    /// <summary>Problema della lettura da mostrare una volta al tecnico (file rovinato, recuperato…).</summary>
    public string? Problem { get; private set; }

    public LocalSecrets Secrets => secrets;

    public event Action? Changed;

    public void Load()
    {
        try
        {
            var result = LocalConnectionFile.Load(path, secrets.Prefixes);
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

    /// <summary>
    /// La connessione pronta per una scheda, con la password decifrata se c'è. <c>Problem</c> spiega una
    /// password salvata che non si legge (la si chiede al collegamento).
    /// </summary>
    public async Task<(ConnectionInfo Info, string? Problem)> ToConnectionInfoAsync(LocalConnection connection, CancellationToken ct)
    {
        var opened = await secrets.UnprotectAsync([connection], ct);
        opened.Passwords.TryGetValue(connection.Id, out var password);
        return (connection.ToConnectionInfo(password, Book.PathOf(connection.FolderId)), opened.Problem);
    }
}
