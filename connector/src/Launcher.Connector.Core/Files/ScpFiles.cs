using Renci.SshNet;
using Renci.SshNet.Common;

namespace Launcher.Connector.Core.Files;

/// <summary>
/// File via SCP: i trasferimenti con il protocollo scp, il resto (elenchi, rinomina, eliminazione…) con i
/// comandi del server. Se il server non ha una shell Unix (alcuni apparati), restano solo i trasferimenti
/// verso un percorso scritto dal tecnico.
/// </summary>
public sealed class ScpFiles(SshTarget target) : SshFiles(target)
{
    private readonly SemaphoreSlim _transfer = new(1, 1);
    private ScpClient? _client;
    private bool _shell;

    public override string Protocol => "SCP";

    public override bool CanList => _shell;

    public override bool CanChangePermissions => _shell;

    public override bool CanElevate => _shell;

    public override async Task ConnectAsync(CancellationToken ct)
    {
        await ScpAsync(ct);
        try
        {
            var (exit, output, _) = await RunAsync("printf %s \"$HOME\"", [], sudo: false, ct);
            var home = output.Trim();
            if (exit == 0 && home.StartsWith('/'))
            {
                // Basta un elenco riuscito per sapere che find va bene.
                await ShellListAsync(home, sudo: false, ct);
                HomeDirectory = home;
                _shell = true;
            }
        }
        catch (Exception ex) when (ex is RemoteFilesException or SshException)
        {
            _shell = false;
        }
    }

    public override Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken ct) =>
        _shell ? ShellListAsync(path, Elevated, ct) : throw new RemoteFilesException("Questo server non permette di elencare i file via SCP.");

    public override async Task<RemoteEntry?> StatAsync(string path, CancellationToken ct) =>
        _shell ? await ShellStatAsync(path, Elevated, ct) : null;

    public override async Task DownloadAsync(string path, Stream destination, Action<long>? progress, CancellationToken ct)
    {
        if (Elevated)
        {
            await ShellDownloadAsync(path, destination, progress, sudo: true, ct);
            return;
        }

        await TransferAsync(client =>
        {
            void OnDownloading(object? sender, ScpDownloadEventArgs e)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(e.Downloaded);
            }

            client.Downloading += OnDownloading;
            try
            {
                client.Download(path, destination);
            }
            finally
            {
                client.Downloading -= OnDownloading;
            }
        }, ct);
    }

    public override Task UploadAsync(Stream source, string path, Action<long>? progress, CancellationToken ct) =>
        Elevated ? ElevatedUploadAsync(source, path, progress, ct) : UploadAsUserAsync(source, path, progress, ct);

    protected override Task UploadAsUserAsync(Stream source, string path, Action<long>? progress, CancellationToken ct) =>
        TransferAsync(client =>
        {
            void OnUploading(object? sender, ScpUploadEventArgs e)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(e.Uploaded);
            }

            client.Uploading += OnUploading;
            try
            {
                client.Upload(source, path);
            }
            finally
            {
                client.Uploading -= OnUploading;
            }
        }, ct);

    public override Task RenameAsync(string path, string newPath, CancellationToken ct) =>
        RequireShell(() => ShellRenameAsync(path, newPath, Elevated, ct));

    public override Task DeleteAsync(RemoteEntry entry, CancellationToken ct) =>
        RequireShell(() => ShellDeleteAsync(entry.Path, Elevated, ct));

    public override Task CreateDirectoryAsync(string path, CancellationToken ct) =>
        RequireShell(() => ShellCreateDirectoryAsync(path, Elevated, ct));

    public override Task ChangePermissionsAsync(string path, int mode, CancellationToken ct) =>
        RequireShell(() => ShellChangePermissionsAsync(path, mode, Elevated, ct));

    private Task RequireShell(Func<Task> operation) =>
        _shell ? operation() : throw new RemoteFilesException("Questo server accetta solo i trasferimenti via SCP.");

    private async Task<ScpClient> ScpAsync(CancellationToken ct)
    {
        if (_client is { IsConnected: true } open)
        {
            return open;
        }

        _client?.Dispose();
        // Percorsi tra apici per la shell del server: qualunque nome arriva com'è.
        var client = new ScpClient(SshLogin.Create(Target), RemotePathTransformation.ShellQuote);
        _client = await ConnectClientAsync(client, ct);
        return _client;
    }

    /// <summary>
    /// Trasferimento SCP (la libreria non ha versioni asincrone): si annulla tra un blocco e l'altro, dagli
    /// eventi di avanzamento, che chiudono il canale del trasferimento e lasciano aperto il collegamento.
    /// </summary>
    private async Task TransferAsync(Action<ScpClient> transfer, CancellationToken ct)
    {
        await _transfer.WaitAsync(ct);
        try
        {
            var client = await ScpAsync(ct);
            try
            {
                await Task.Run(() => transfer(client), CancellationToken.None);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            catch (ScpException ex)
            {
                throw new RemoteFilesException(DescribeScp(ex.Message), ex);
            }
            catch (SshException ex)
            {
                throw new RemoteFilesException("Trasferimento SCP non riuscito: " + ex.Message, ex);
            }
        }
        finally
        {
            _transfer.Release();
        }
    }

    private static string DescribeScp(string message) =>
        message.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            ? "Permesso negato: per le cartelle di sistema attiva Amministratore (sudo)."
            : message.Contains("No such file", StringComparison.OrdinalIgnoreCase)
                ? "Il file o la cartella non esiste."
                : "Trasferimento SCP non riuscito: " + message.Trim();

    public override async ValueTask DisposeAsync()
    {
        if (_client is { } client)
        {
            _client = null;
            if (client.IsConnected)
            {
                client.Disconnect();
            }

            client.Dispose();
        }

        _transfer.Dispose();
        await base.DisposeAsync();
    }
}
