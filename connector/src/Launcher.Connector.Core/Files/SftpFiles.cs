using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Launcher.Connector.Core.Files;

/// <summary>File via SFTP; con <see cref="SshFiles.Elevated"/> le operazioni passano dai comandi con sudo.</summary>
public sealed class SftpFiles(SshTarget target) : SshFiles(target)
{
    private SftpClient? _client;

    public override string Protocol => "SFTP";

    private SftpClient Client => _client ?? throw new InvalidOperationException("SFTP non collegato.");

    public override async Task ConnectAsync(CancellationToken ct)
    {
        var client = new SftpClient(SshLogin.Create(Target)) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
        _client = await ConnectClientAsync(client, ct);
        HomeDirectory = string.IsNullOrEmpty(_client.WorkingDirectory) ? "/" : _client.WorkingDirectory;
    }

    public override async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken ct)
    {
        if (Elevated)
        {
            return await ShellListAsync(path, sudo: true, ct);
        }

        var entries = new List<RemoteEntry>();
        await Sftp(async () =>
        {
            await foreach (var file in Client.ListDirectoryAsync(path, ct))
            {
                if (file.Name is "." or "..")
                {
                    continue;
                }

                var isDirectory = file.IsDirectory;
                if (file.IsSymbolicLink)
                {
                    // Il link porta a una cartella? L'elenco dà il link stesso, non la destinazione.
                    try
                    {
                        isDirectory = (await Client.GetAttributesAsync(file.FullName, ct)).IsDirectory;
                    }
                    catch (SftpPathNotFoundException)
                    {
                        // Link interrotto: resta un file.
                    }
                    catch (SftpPermissionDeniedException)
                    {
                    }
                }

                entries.Add(ToEntry(file.Name, file.FullName, isDirectory, file.Attributes, file.IsSymbolicLink));
            }
        });
        return entries;
    }

    public override async Task<RemoteEntry?> StatAsync(string path, CancellationToken ct)
    {
        if (Elevated)
        {
            return await ShellStatAsync(path, sudo: true, ct);
        }

        try
        {
            var attributes = await Client.GetAttributesAsync(path, ct);
            return ToEntry(RemotePath.Name(path), path, attributes.IsDirectory, attributes, isLink: false);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
        catch (SshException ex)
        {
            throw Describe(ex);
        }
    }

    public override Task DownloadAsync(string path, Stream destination, Action<long>? progress, CancellationToken ct) =>
        Elevated
            ? ShellDownloadAsync(path, destination, progress, sudo: true, ct)
            : Sftp(() => Client.DownloadFileAsync(path, destination,
                progress is null ? null : new Reporter<DownloadFileProgressReport>(report => progress((long)report.TotalBytesDownloaded)), ct));

    public override Task UploadAsync(Stream source, string path, Action<long>? progress, CancellationToken ct) =>
        Elevated ? ElevatedUploadAsync(source, path, progress, ct) : UploadAsUserAsync(source, path, progress, ct);

    protected override Task UploadAsUserAsync(Stream source, string path, Action<long>? progress, CancellationToken ct) =>
        Sftp(() => Client.UploadFileAsync(source, path, canOverride: true,
            progress is null ? null : new Reporter<UploadFileProgressReport>(report => progress((long)report.TotalBytesUploaded)), ct));

    public override Task RenameAsync(string path, string newPath, CancellationToken ct) =>
        Elevated ? ShellRenameAsync(path, newPath, sudo: true, ct) : Sftp(() => Client.RenameFileAsync(path, newPath, ct));

    public override async Task DeleteAsync(RemoteEntry entry, CancellationToken ct)
    {
        if (Elevated)
        {
            await ShellDeleteAsync(entry.Path, sudo: true, ct);
            return;
        }

        // Un link a una cartella si toglie come file: la cartella a cui porta resta com'è.
        if (entry.IsDirectory && !entry.IsLink)
        {
            await DeleteDirectoryAsync(entry.Path, ct);
        }
        else
        {
            await Sftp(() => Client.DeleteFileAsync(entry.Path, ct));
        }
    }

    private async Task DeleteDirectoryAsync(string path, CancellationToken ct)
    {
        var children = new List<ISftpFile>();
        await Sftp(async () =>
        {
            await foreach (var file in Client.ListDirectoryAsync(path, ct))
            {
                if (file.Name is not ("." or ".."))
                {
                    children.Add(file);
                }
            }
        });
        foreach (var child in children)
        {
            ct.ThrowIfCancellationRequested();
            if (child.IsDirectory && !child.IsSymbolicLink)
            {
                await DeleteDirectoryAsync(child.FullName, ct);
            }
            else
            {
                await Sftp(() => Client.DeleteFileAsync(child.FullName, ct));
            }
        }

        await Sftp(() => Client.DeleteDirectoryAsync(path, ct));
    }

    public override Task CreateDirectoryAsync(string path, CancellationToken ct) =>
        Elevated ? ShellCreateDirectoryAsync(path, sudo: true, ct) : Sftp(() => Client.CreateDirectoryAsync(path, ct));

    public override Task ChangePermissionsAsync(string path, int mode, CancellationToken ct) =>
        Elevated
            ? ShellChangePermissionsAsync(path, mode, sudo: true, ct)
            : Sftp(() => Task.Run(() => Client.ChangePermissions(path, OctalDigits(mode)), ct));

    /// <summary>SSH.NET vuole i permessi con le cifre ottali scritte in decimale (640 per rw-r-----).</summary>
    private static short OctalDigits(int mode) =>
        short.Parse(FilePermissions.ToOctal(mode), System.Globalization.CultureInfo.InvariantCulture);

    private static RemoteEntry ToEntry(string name, string path, bool isDirectory, SftpFileAttributes attributes, bool isLink) =>
        new(name, path, isDirectory, isDirectory ? 0 : attributes.Size, attributes.LastWriteTime, Mode(attributes),
            attributes.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture), isLink);

    private static int Mode(SftpFileAttributes a)
    {
        var bits = new[]
        {
            a.IsUIDBitSet, a.IsGroupIDBitSet, a.IsStickyBitSet,
            a.OwnerCanRead, a.OwnerCanWrite, a.OwnerCanExecute,
            a.GroupCanRead, a.GroupCanWrite, a.GroupCanExecute,
            a.OthersCanRead, a.OthersCanWrite, a.OthersCanExecute,
        };
        var mode = 0;
        foreach (var bit in bits)
        {
            mode = (mode << 1) | (bit ? 1 : 0);
        }

        return mode;
    }

    /// <summary>Errori SFTP come messaggi per il tecnico.</summary>
    private static async Task Sftp(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (SshException ex)
        {
            throw Describe(ex);
        }
    }

    private static RemoteFilesException Describe(SshException ex) => ex switch
    {
        SftpPermissionDeniedException => new RemoteFilesException("Permesso negato: per le cartelle di sistema attiva Amministratore (sudo).", ex),
        SftpPathNotFoundException => new RemoteFilesException("Il file o la cartella non esiste.", ex),
        SshConnectionException => new RemoteFilesException("Connessione SFTP chiusa: " + ex.Message, ex),
        _ => new RemoteFilesException(ex.Message, ex),
    };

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

        await base.DisposeAsync();
    }

    /// <summary>Avanzamento riportato subito, sul thread del trasferimento (Progress&lt;T&gt; passerebbe dalla UI).</summary>
    private sealed class Reporter<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
