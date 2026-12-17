namespace Launcher.Connector.Core.Files;

/// <summary>Errore comprensibile per il tecnico (permessi, file inesistente, sudo rifiutato…).</summary>
public sealed class RemoteFilesException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>File sul server, con SFTP, SCP o FTP.</summary>
public interface IRemoteFiles : IAsyncDisposable
{
    /// <summary>Nome del protocollo, per i messaggi.</summary>
    string Protocol { get; }

    /// <summary>Cartella da cui si parte (la home dell'utente, se il server la indica).</summary>
    string HomeDirectory { get; }

    /// <summary>Il server sa elencare le cartelle (con SCP verso alcuni apparati no: si scrive il percorso).</summary>
    bool CanList { get; }

    bool CanChangePermissions { get; }

    /// <summary>Si può passare a sudo per le cartelle di sistema (solo SFTP e SCP verso server Unix).</summary>
    bool CanElevate { get; }

    /// <summary>Operazioni come amministratore, con sudo e la password dell'accesso.</summary>
    bool Elevated { get; set; }

    Task ConnectAsync(CancellationToken ct);

    Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken ct);

    Task DownloadAsync(string path, Stream destination, Action<long>? progress, CancellationToken ct);

    Task UploadAsync(Stream source, string path, Action<long>? progress, CancellationToken ct);

    Task RenameAsync(string path, string newPath, CancellationToken ct);

    /// <summary>Elimina il file o la cartella con tutto il contenuto.</summary>
    Task DeleteAsync(RemoteEntry entry, CancellationToken ct);

    Task CreateDirectoryAsync(string path, CancellationToken ct);

    Task ChangePermissionsAsync(string path, int mode, CancellationToken ct);

    /// <summary>Il percorso esiste (file o cartella): null se non esiste.</summary>
    Task<RemoteEntry?> StatAsync(string path, CancellationToken ct);
}
