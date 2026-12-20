using System.Text.Json;
using System.Windows.Threading;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Local;
using Launcher.Connector.Core.Ssh;

namespace Launcher.Connector.Services;

/// <summary>
/// Le connessioni locali del tecnico in memoria, salvate nel file a ogni modifica. Un file di un Launcher più
/// recente si usa ma non si modifica; i problemi di lettura finiscono nel registro e in <see cref="Problem"/>.
/// Il file può cambiare da fuori (Documenti sincronizzati con OneDrive e usati da un altro PC): il Launcher se
/// ne accorge dall'impronta, lo rilegge da solo e, prima di ogni salvataggio, riparte dal file com'è sul
/// disco, così non cancella mai le modifiche fatte altrove.
/// </summary>
public sealed class LocalConnectionStore(string path, LocalSecrets secrets)
{
    private string? _fingerprint;
    private FileSystemWatcher? _watcher;
    private DispatcherTimer? _settle;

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
            _fingerprint = LocalConnectionFile.Fingerprint(path);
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

    /// <summary>
    /// Rilegge il file se è cambiato da fuori. Restituisce un messaggio per il tecnico se non si è potuto
    /// (file che si sta ancora sincronizzando), null se è tutto aggiornato.
    /// </summary>
    public string? Reload()
    {
        var current = LocalConnectionFile.Fingerprint(path);
        if (current is null || current == _fingerprint)
        {
            return null;
        }

        if (LocalConnectionFile.TryRead(path, secrets.Prefixes, out var fingerprint) is not { } result)
        {
            Log.Warn("Connessioni locali cambiate da fuori ma non ancora leggibili: si riprova più tardi");
            return "Il file delle connessioni sta cambiando: riprova tra poco.";
        }

        Apply(result, fingerprint);
        Log.Info("Connessioni locali rilette: il file è cambiato da fuori");
        Changed?.Invoke();
        return null;
    }

    /// <summary>
    /// Si accorge da solo dei cambiamenti del file (OneDrive, un altro Launcher) e lo rilegge, un attimo dopo
    /// l'ultimo cambiamento, nel thread della finestra.
    /// </summary>
    public void Watch(Dispatcher dispatcher)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (_watcher is not null || folder is null || !Directory.Exists(folder))
        {
            return;
        }

        _settle = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
        {
            _settle!.Stop();
            Reload();
        }, dispatcher);
        _settle.Stop();
        try
        {
            _watcher = new FileSystemWatcher(folder, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            FileSystemEventHandler changed = (_, _) => dispatcher.BeginInvoke(Restart);
            _watcher.Changed += changed;
            _watcher.Created += changed;
            _watcher.Renamed += (_, _) => dispatcher.BeginInvoke(Restart);
            _watcher.Error += (_, e) => Log.Warn("Controllo del file delle connessioni interrotto: " + e.GetException().Message);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            // Solo la rilettura automatica: resta il pulsante Aggiorna e il controllo prima di salvare.
            Log.Warn("Il file delle connessioni non si può controllare: " + ex.Message);
            _watcher?.Dispose();
            _watcher = null;
        }

        void Restart()
        {
            _settle!.Stop();
            _settle.Start();
        }
    }

    /// <summary>Applica una modifica e salva; eccezione con un messaggio da mostrare se non si può.</summary>
    public void Update(Func<LocalConnectionBook, LocalConnectionBook> change)
    {
        if (ReadOnly)
        {
            throw new InvalidOperationException(Problem ?? "Le connessioni locali sono in sola lettura.");
        }

        // Il file è cambiato da fuori: la modifica si applica a quello, non alla copia in memoria.
        var current = LocalConnectionFile.Fingerprint(path);
        if (current is not null && current != _fingerprint)
        {
            if (LocalConnectionFile.TryRead(path, secrets.Prefixes, out var fingerprint) is not { } result)
            {
                throw new InvalidOperationException("Il file delle connessioni sta cambiando: riprova tra poco.");
            }

            Log.Info("Connessioni locali cambiate da fuori: rilette prima di salvare");
            Apply(result, fingerprint);
            Changed?.Invoke();
            if (ReadOnly)
            {
                throw new InvalidOperationException(Problem ?? "Le connessioni locali sono in sola lettura.");
            }
        }

        var updated = change(Book);
        if (ReferenceEquals(updated, Book))
        {
            return;
        }

        try
        {
            _fingerprint = LocalConnectionFile.Save(path, updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Error("Connessioni locali non salvate", ex);
            throw new InvalidOperationException("Connessioni non salvate: " + ex.Message, ex);
        }

        Book = updated;
        Changed?.Invoke();
    }

    private void Apply(LocalLoadResult result, string? fingerprint)
    {
        Book = result.Book;
        ReadOnly = result.ReadOnly;
        Problem = result.Problem;
        _fingerprint = fingerprint;
        foreach (var warning in result.Warnings)
        {
            Log.Warn("Connessioni locali: " + warning);
        }
    }

    /// <summary>
    /// La connessione pronta per una scheda, con la password decifrata se c'è. <c>Problem</c> spiega una
    /// password salvata che non si legge (la si chiede al collegamento).
    /// </summary>
    public async Task<(ConnectionInfo Info, string? Problem)> ToConnectionInfoAsync(LocalConnection connection, CancellationToken ct)
    {
        if (!ConnectorSettings.LocalPasswordsAllowed)
        {
            // Criterio LocalPasswords = 0: anche password e chiavi salvate prima del divieto restano nel file ma
            // non si usano più; la password si scrive al collegamento, come per una connessione senza.
            if (connection.Password is not null || connection.KeySource == SshKeySource.Stored)
            {
                Log.Info($"Connessione locale {connection.Name}: password e chiavi salvate disattivate dal criterio LocalPasswords");
            }

            var bare = connection with
            {
                Password = null,
                PrivateKey = null,
                KeySource = connection.KeySource == SshKeySource.Stored ? null : connection.KeySource,
            };
            return (bare.ToConnectionInfo(null, Book.PathOf(connection.FolderId)), null);
        }

        // Password e chiave insieme: con la chiave del portale la si chiede una volta sola.
        var keyId = LocalConnection.KeySecretId(connection.Id);
        var opened = await secrets.UnprotectSecretsAsync(
            [(connection.Id, connection.Password, "password"), (keyId, connection.KeySource == SshKeySource.Stored ? connection.PrivateKey : null, "chiave SSH")], ct);
        opened.Passwords.TryGetValue(connection.Id, out var password);
        var key = opened.Passwords.TryGetValue(keyId, out var keyText) ? SshKeyMaterial.Parse(keyText) : null;
        return (connection.ToConnectionInfo(password, Book.PathOf(connection.FolderId), key), opened.Problem);
    }
}
