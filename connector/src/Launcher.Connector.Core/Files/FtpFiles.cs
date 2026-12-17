using System.Globalization;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using FluentFTP;
using FluentFTP.Exceptions;

namespace Launcher.Connector.Core.Files;

/// <summary>
/// Dispositivo FTP. <paramref name="TrustCertificate"/> decide sui certificati FTPS non validi (gli apparati
/// li hanno quasi sempre autofirmati): riceve l'impronta SHA256 e il motivo. <paramref name="AllowPlain"/>
/// decide se collegarsi in chiaro quando la cifratura non c'è o non riesce: riceve il motivo, e la password
/// a quel punto non è ancora partita.
/// </summary>
public sealed record FtpTarget(string Host, int Port, string? User, string? Password,
    Func<string, string, bool> TrustCertificate, Func<string, bool> AllowPlain);

/// <summary>
/// File via FTP. Prima si chiede la cifratura (FTPS esplicito, AUTH TLS, prima di utente e password); se il
/// dispositivo non la offre o non riesce (apparati vecchi con TLS superato) si chiede al tecnico se collegarsi
/// in chiaro. Un certificato rifiutato dal tecnico chiude la connessione. Un comando alla volta: FTP non ne fa
/// due insieme.
/// </summary>
public sealed class FtpFiles(FtpTarget target) : IRemoteFiles
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AsyncFtpClient? _client;
    private bool _certificateRejected;

    public string Protocol => IsEncrypted ? "FTPS" : "FTP";

    /// <summary>Comandi e dati cifrati (FTPS): false se il dispositivo non lo offre.</summary>
    public bool IsEncrypted => _client?.IsEncrypted == true;

    public string HomeDirectory { get; private set; } = "/";

    public bool CanList => true;

    public bool CanChangePermissions => true;

    public bool CanElevate => false;

    public bool Elevated
    {
        get => false;
        set
        {
            if (value)
            {
                throw new NotSupportedException("Sudo non è disponibile via FTP.");
            }
        }
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        try
        {
            _client = await ConnectAsync(FtpEncryptionMode.Explicit, ct);
        }
        catch (Exception ex) when (!_certificateRejected && TlsProblem(ex) is { } problem)
        {
            if (!target.AllowPlain(problem))
            {
                throw new RemoteFilesException("Connessione annullata: il dispositivo non offre una connessione cifrata.", ex);
            }

            _client = await ConnectAsync(FtpEncryptionMode.None, ct);
        }

        HomeDirectory = await Run(client => client.GetWorkingDirectory(ct), ct) is { Length: > 0 } home && home.StartsWith('/') ? home : "/";
    }

    private async Task<AsyncFtpClient> ConnectAsync(FtpEncryptionMode encryption, CancellationToken ct)
    {
        var user = string.IsNullOrEmpty(target.User) ? "anonymous" : target.User;
        var client = new AsyncFtpClient(target.Host, user, target.Password ?? "", target.Port, new FtpConfig
        {
            EncryptionMode = encryption,
            DataConnectionType = FtpDataConnectionType.AutoPassive,
            ValidateAnyCertificate = false,
            ConnectTimeout = 20_000,
            ReadTimeout = 30_000,
            DataConnectionConnectTimeout = 20_000,
            RetryAttempts = 1,
        });
        client.ValidateCertificate += OnValidateCertificate;
        try
        {
            await client.Connect(ct);
            return client;
        }
        catch (Exception ex)
        {
            await client.DisposeAsync();
            if (ex is OperationCanceledException || (encryption == FtpEncryptionMode.Explicit && !_certificateRejected && TlsProblem(ex) is not null))
            {
                throw;
            }

            throw Describe(ex);
        }
    }

    private void OnValidateCertificate(object? sender, FtpSslValidationEventArgs e)
    {
        if (e.PolicyErrors == SslPolicyErrors.None)
        {
            e.Accept = true;
            return;
        }

        var fingerprint = Convert.ToHexString(SHA256.HashData(e.Certificate.GetRawCertData()));
        e.Accept = target.TrustCertificate(fingerprint, CertificateProblem(e.PolicyErrors));
        _certificateRejected |= !e.Accept;
    }

    /// <summary>Perché il certificato non è valido, per la domanda al tecnico.</summary>
    public static string CertificateProblem(SslPolicyErrors errors)
    {
        var problems = new List<string>();
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            problems.Add("non è firmato da un'autorità riconosciuta (di solito è autofirmato)");
        }

        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            problems.Add("è intestato a un nome diverso dall'indirizzo usato");
        }

        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
        {
            problems.Add("non è stato inviato");
        }

        return problems.Count == 0 ? "non è valido" : string.Join(", inoltre ", problems);
    }

    /// <summary>Perché la connessione cifrata non è riuscita; null se l'errore è un altro.</summary>
    private static string? TlsProblem(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case FtpInvalidCertificateException:
                    return null;
                case FtpSecurityNotAvailableException:
                    return "Il dispositivo non offre FTPS (FTP cifrato).";
                case AuthenticationException and not InvalidCredentialException:
                    return "La cifratura (FTPS) non è riuscita: il dispositivo usa probabilmente una versione di TLS superata.";
            }
        }

        return null;
    }

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken ct) =>
        Run<IReadOnlyList<RemoteEntry>>(async client =>
        {
            // Per una cartella che non esiste o non si legge molti server rispondono con un elenco vuoto, o con
            // la cartella stessa: in quei casi si controlla che si possa entrare.
            var items = (await client.GetListing(path, FtpListOption.AllFiles, ct))
                .Where(item => item.Name is not ("." or ".."))
                .ToList();
            var onlySelf = items.Count == 1 && items[0].Name == RemotePath.Name(path);
            if ((items.Count == 0 || onlySelf) && !await client.DirectoryExists(path, ct))
            {
                throw new RemoteFilesException("La cartella non esiste o non è leggibile con questo utente.");
            }

            return [.. items.Select(item => ToEntry(item, path))];
        }, ct, path);

    public Task<RemoteEntry?> StatAsync(string path, CancellationToken ct) =>
        Run(async client =>
        {
            if (path == "/")
            {
                return new RemoteEntry("/", "/", true, 0, null);
            }

            // MLST non c'è su tutti i dispositivi: altrimenti si chiede se esiste come cartella o come file.
            if (await client.GetObjectInfo(path, token: ct) is { } item)
            {
                return ToEntry(item, RemotePath.Parent(path) ?? "/");
            }

            if (await client.DirectoryExists(path, ct))
            {
                return new RemoteEntry(RemotePath.Name(path), path, true, 0, null);
            }

            return await client.FileExists(path, ct) ? new RemoteEntry(RemotePath.Name(path), path, false, 0, null) : null;
        }, ct, path);

    public Task DownloadAsync(string path, Stream destination, Action<long>? progress, CancellationToken ct) =>
        Run(async client =>
        {
            if (!await client.DownloadStream(destination, path, 0, Progress(progress), ct))
            {
                throw new RemoteFilesException("Download non riuscito.");
            }
        }, ct, path);

    public Task UploadAsync(Stream source, string path, Action<long>? progress, CancellationToken ct) =>
        Run(async client =>
        {
            if (await client.UploadStream(source, path, FtpRemoteExists.Overwrite, false, Progress(progress), ct) == FtpStatus.Failed)
            {
                throw new RemoteFilesException("Caricamento non riuscito.");
            }
        }, ct, path);

    public Task RenameAsync(string path, string newPath, CancellationToken ct) =>
        Run(client => client.Rename(path, newPath, ct), ct, path, newPath);

    public Task DeleteAsync(RemoteEntry entry, CancellationToken ct) =>
        Run(client => entry.IsDirectory && !entry.IsLink ? client.DeleteDirectory(entry.Path, ct) : client.DeleteFile(entry.Path, ct), ct, entry.Path);

    public Task CreateDirectoryAsync(string path, CancellationToken ct) =>
        Run(async client =>
        {
            if (!await client.CreateDirectory(path, false, ct))
            {
                throw new RemoteFilesException("La cartella esiste già.");
            }
        }, ct, path);

    /// <summary>SITE CHMOD: FluentFTP vuole i permessi con le cifre ottali scritte in decimale (755).</summary>
    public Task ChangePermissionsAsync(string path, int mode, CancellationToken ct) =>
        Run(client => client.SetFilePermissions(path, int.Parse(FilePermissions.ToOctal(mode & 0x1FF), CultureInfo.InvariantCulture), ct), ct, path);

    private static RemoteEntry ToEntry(FtpListItem item, string directory)
    {
        var isLink = item.Type == FtpObjectType.Link;
        var isDirectory = item.Type == FtpObjectType.Directory || (isLink && item.LinkObject?.Type == FtpObjectType.Directory);
        var path = item.FullName is { Length: > 0 } full && full.StartsWith('/') ? full : RemotePath.Combine(directory, item.Name);
        int? mode = item.Chmod > 0 ? FilePermissions.ParseOctal(item.Chmod.ToString(CultureInfo.InvariantCulture)) : null;
        DateTime? modified = item.Modified == DateTime.MinValue ? null : item.Modified;
        return new RemoteEntry(item.Name, path, isDirectory, isDirectory ? 0 : Math.Max(item.Size, 0), modified, mode,
            string.IsNullOrEmpty(item.RawOwner) ? null : item.RawOwner, isLink);
    }

    private static Reporter? Progress(Action<long>? progress) => progress is null ? null : new Reporter(progress);

    private Task Run(Func<AsyncFtpClient, Task> operation, CancellationToken ct, params string[] paths) =>
        Run<bool>(async client =>
        {
            await operation(client);
            return true;
        }, ct, paths);

    private async Task<T> Run<T>(Func<AsyncFtpClient, Task<T>> operation, CancellationToken ct, params string[] paths)
    {
        var client = _client ?? throw new InvalidOperationException("FTP non collegato.");
        // FluentFTP trasforma "\" in "/": un nome così finirebbe in un'altra cartella.
        if (paths.Any(path => path.Contains('\\', StringComparison.Ordinal)))
        {
            throw new RemoteFilesException("Via FTP i nomi con la barra rovesciata (\\) non si possono usare.");
        }

        await _gate.WaitAsync(ct);
        try
        {
            return await operation(client);
        }
        catch (Exception ex) when (ex is FtpException or IOException or TimeoutException or System.Net.Sockets.SocketException)
        {
            throw Describe(ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Exception Describe(Exception ex) => ex switch
    {
        FtpAuthenticationException => new RemoteFilesException("Credenziali rifiutate dal dispositivo FTP.", ex),
        FtpInvalidCertificateException or AuthenticationException when _certificateRejected =>
            new RemoteFilesException("Connessione annullata: certificato del dispositivo non accettato.", ex),
        FtpCommandException command when command.CompletionCode is "550" or "553" =>
            new RemoteFilesException("Operazione rifiutata dal dispositivo: " + command.Message, ex),
        System.Net.Sockets.SocketException or TimeoutException =>
            new RemoteFilesException($"{target.Host}:{target.Port} non raggiungibile: {ex.Message}", ex),
        RemoteFilesException => ex,
        _ => new RemoteFilesException("FTP: " + ex.Message, ex),
    };

    public async ValueTask DisposeAsync()
    {
        if (_client is { } client)
        {
            _client = null;
            try
            {
                if (client.IsConnected)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await client.Disconnect(timeout.Token);
                }
            }
            catch (Exception ex) when (ex is FtpException or IOException or OperationCanceledException or System.Net.Sockets.SocketException)
            {
                // Chiusura: il dispositivo può aver già chiuso.
            }

            await client.DisposeAsync();
        }

        _gate.Dispose();
    }

    private sealed class Reporter(Action<long> report) : IProgress<FtpProgress>
    {
        public void Report(FtpProgress value) => report(value.TransferredBytes);
    }
}
