using System.Text;

namespace Launcher.Connector.Core.Files;

/// <summary>Cosa fare con un file che esiste già nella destinazione.</summary>
public enum OverwriteChoice
{
    Overwrite,
    Skip,
    OverwriteAll,
    SkipAll,
    Cancel,
}

/// <summary>Un elemento da trasferire: cartella da creare o file da copiare.</summary>
public sealed record TransferItem(string Source, string Destination, bool IsDirectory, long Size);

/// <summary>Avanzamento: file in corso, byte copiati e byte totali.</summary>
public sealed record TransferProgress(string Name, long Done, long Total);

/// <summary>
/// Trasferimenti di file e cartelle tra PC e server: prima l'elenco completo (per il totale e per chiedere
/// una volta sola cosa fare con i file esistenti), poi la copia, un file alla volta.
/// </summary>
public static class FileTransfers
{
    /// <summary>Profondità massima delle cartelle: oltre si ferma (link circolari, percorsi anomali).</summary>
    public const int MaxDepth = 64;

    /// <summary>Elenco per caricare file o cartelle del PC nella cartella del server.</summary>
    public static IReadOnlyList<TransferItem> PlanUpload(IEnumerable<string> localPaths, string remoteDirectory)
    {
        var items = new List<TransferItem>();
        foreach (var path in localPaths)
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            if (Directory.Exists(path))
            {
                AddLocalDirectory(items, path, RemotePath.Combine(remoteDirectory, name), 0);
            }
            else if (File.Exists(path))
            {
                items.Add(new TransferItem(path, RemotePath.Combine(remoteDirectory, name), false, new FileInfo(path).Length));
            }
        }

        return items;
    }

    private static void AddLocalDirectory(List<TransferItem> items, string path, string remote, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new RemoteFilesException($"Cartelle troppo annidate: {path}");
        }

        items.Add(new TransferItem(path, remote, true, 0));
        var directory = new DirectoryInfo(path);
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            // Collegamenti e giunzioni di Windows: si copiano i file, non si seguono le cartelle collegate.
            if (entry is DirectoryInfo child)
            {
                if (child.LinkTarget is null)
                {
                    AddLocalDirectory(items, child.FullName, RemotePath.Combine(remote, child.Name), depth + 1);
                }
            }
            else if (entry is FileInfo file)
            {
                items.Add(new TransferItem(file.FullName, RemotePath.Combine(remote, file.Name), false, file.Length));
            }
        }
    }

    /// <summary>Elenco per scaricare file o cartelle del server nella cartella del PC.</summary>
    public static async Task<IReadOnlyList<TransferItem>> PlanDownloadAsync(IRemoteFiles files, IEnumerable<RemoteEntry> entries,
        string localDirectory, CancellationToken ct)
    {
        var items = new List<TransferItem>();
        foreach (var entry in entries)
        {
            var local = Path.Combine(localDirectory, LocalName(entry.Name));
            if (entry.IsDirectory)
            {
                await AddRemoteDirectoryAsync(files, items, entry.Path, local, 0, ct);
            }
            else
            {
                items.Add(new TransferItem(entry.Path, local, false, entry.Size));
            }
        }

        return items;
    }

    private static async Task AddRemoteDirectoryAsync(IRemoteFiles files, List<TransferItem> items, string path, string local,
        int depth, CancellationToken ct)
    {
        if (depth > MaxDepth)
        {
            throw new RemoteFilesException($"Cartelle troppo annidate: {path}");
        }

        items.Add(new TransferItem(path, local, true, 0));
        foreach (var child in await files.ListAsync(path, ct))
        {
            var target = Path.Combine(local, LocalName(child.Name));
            if (child.IsDirectory)
            {
                // Dentro una cartella non si seguono i link ad altre cartelle: potrebbero girare in tondo.
                if (!child.IsLink)
                {
                    await AddRemoteDirectoryAsync(files, items, child.Path, target, depth + 1, ct);
                }
            }
            else
            {
                items.Add(new TransferItem(child.Path, target, false, child.Size));
            }
        }
    }

    /// <summary>
    /// Nome valido sul PC per un file del server: i caratteri che Windows non accetta (e la barra rovesciata,
    /// che sarebbe un separatore) diventano "_", e i nomi riservati (CON, NUL…) prendono un "_" davanti.
    /// </summary>
    public static string LocalName(string remoteName)
    {
        var name = new StringBuilder(remoteName.Length);
        foreach (var c in remoteName)
        {
            name.Append(c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' || char.IsControl(c) ? '_' : c);
        }

        var text = name.ToString().TrimEnd(' ', '.');
        if (text.Length == 0)
        {
            return "_";
        }

        var stem = text.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]))
            ? "_" + text
            : text;
    }
}

/// <summary>
/// Esegue un elenco di trasferimenti. <see cref="AskOverwrite"/> decide per i file che esistono già;
/// "sovrascrivi tutti" e "salta tutti" valgono per il resto del trasferimento.
/// </summary>
public sealed class TransferRun(IRemoteFiles files, IReadOnlyList<TransferItem> items)
{
    private readonly Dictionary<string, HashSet<string>?> _remoteNames = new(StringComparer.Ordinal);
    private OverwriteChoice? _always;

    public Func<string, Task<OverwriteChoice>> AskOverwrite { get; init; } = _ => Task.FromResult(OverwriteChoice.Overwrite);

    public Action<TransferProgress>? Progress { get; init; }

    public long Total { get; } = items.Sum(item => item.Size);

    public int Copied { get; private set; }

    public int Skipped { get; private set; }

    public async Task UploadAsync(CancellationToken ct)
    {
        long done = 0;
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var name = RemotePath.Name(item.Destination);
            if (item.IsDirectory)
            {
                if (await RemoteExistsAsync(item.Destination, ct) is not true)
                {
                    await files.CreateDirectoryAsync(item.Destination, ct);
                    Remember(item.Destination);
                }

                continue;
            }

            if (await RemoteExistsAsync(item.Destination, ct) is true && !await OverwriteAsync(name))
            {
                Skipped++;
                done += item.Size;
                continue;
            }

            var start = done;
            await using (var source = new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true))
            {
                await files.UploadAsync(source, item.Destination, bytes => Progress?.Invoke(new TransferProgress(name, start + bytes, Total)), ct);
            }

            Remember(item.Destination);
            done += item.Size;
            Copied++;
            Progress?.Invoke(new TransferProgress(name, done, Total));
        }
    }

    public async Task DownloadAsync(CancellationToken ct)
    {
        long done = 0;
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(item.Destination);

            // Una cartella o un file che sul PC esiste già come collegamento (simbolico o giunzione)
            // porterebbe la scrittura in un'altra posizione: ci si ferma invece di seguirlo. La cartella
            // scelta dal tecnico vale com'è; i normali segnaposto di OneDrive non sono collegamenti.
            if (IsLink(item.Destination))
            {
                throw new RemoteFilesException($"\"{name}\" sul PC è un collegamento a un'altra posizione: download fermato, non si scrive attraverso i collegamenti");
            }

            if (item.IsDirectory)
            {
                Directory.CreateDirectory(item.Destination);
                continue;
            }

            if ((File.Exists(item.Destination) || Directory.Exists(item.Destination)) && !await OverwriteAsync(name))
            {
                Skipped++;
                done += item.Size;
                continue;
            }

            var start = done;
            var completed = false;
            try
            {
                await using (var destination = new FileStream(item.Destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await files.DownloadAsync(item.Source, destination, bytes => Progress?.Invoke(new TransferProgress(name, start + bytes, Total)), ct);
                }

                completed = true;
            }
            finally
            {
                // Un file scaricato a metà non deve sembrare completo.
                if (!completed)
                {
                    TryDelete(item.Destination);
                }
            }

            done += item.Size;
            Copied++;
            Progress?.Invoke(new TransferProgress(name, done, Total));
        }
    }

    private async Task<bool> OverwriteAsync(string name)
    {
        var choice = _always ?? await AskOverwrite(name);
        switch (choice)
        {
            case OverwriteChoice.OverwriteAll:
                _always = OverwriteChoice.Overwrite;
                return true;
            case OverwriteChoice.SkipAll:
                _always = OverwriteChoice.Skip;
                return false;
            case OverwriteChoice.Cancel:
                throw new OperationCanceledException();
            default:
                return choice == OverwriteChoice.Overwrite;
        }
    }

    /// <summary>Il percorso esiste sul server? Un elenco per cartella; null se il server non sa elencare.</summary>
    private async Task<bool?> RemoteExistsAsync(string path, CancellationToken ct)
    {
        if (!files.CanList || RemotePath.Parent(path) is not { } parent)
        {
            return null;
        }

        if (!_remoteNames.TryGetValue(parent, out var names))
        {
            try
            {
                names = [.. (await files.ListAsync(parent, ct)).Select(entry => entry.Name)];
            }
            catch (RemoteFilesException)
            {
                // Cartella appena creata o non leggibile: il caricamento dirà se c'è un problema.
                names = [];
            }

            _remoteNames[parent] = names;
        }

        return names?.Contains(RemotePath.Name(path));
    }

    private void Remember(string path)
    {
        if (RemotePath.Parent(path) is { } parent && _remoteNames.TryGetValue(parent, out var names))
        {
            names?.Add(RemotePath.Name(path));
        }

        _remoteNames.TryAdd(path, []);
    }

    /// <summary>Il percorso è un collegamento simbolico o una giunzione (anche se punta a qualcosa che non c'è)?</summary>
    private static bool IsLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
