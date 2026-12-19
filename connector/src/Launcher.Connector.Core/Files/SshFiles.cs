using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Launcher.Connector.Core.Files;

/// <summary>
/// Server SSH da raggiungere: indirizzo (o tunnel), utente, password e verifica della chiave del server. Con
/// <paramref name="Key"/> l'accesso prova prima la chiave (salvata, del portale, dell'agent o un file); la
/// password, se c'è, resta come seconda possibilità e per sudo.
/// </summary>
public sealed record SshTarget(string Host, int Port, string User, string Password, Func<string, bool> TrustHostKey, Ssh.SshKeyCredential? Key = null)
{
    public override string ToString() => $"SshTarget {{ Host = {Host}, Port = {Port}, User = {User} }}";
}

/// <summary>
/// Accesso SSH come nel terminale: chiave privata (se indicata), password, oppure domande e risposte
/// (keyboard-interactive). <see cref="Ssh.SshKeyException"/> o <see cref="Ssh.SshAgentException"/> se la
/// chiave non si apre o l'agent non risponde.
/// </summary>
public static class SshLogin
{
    /// <summary>
    /// Apre la chiave (o chiede all'agent le sue) fuori dal thread dell'interfaccia: l'agent è una pipe e può
    /// far attendere qualche secondo. Null se l'accesso non usa chiavi.
    /// </summary>
    public static Task<IReadOnlyList<IPrivateKeySource>?> KeysAsync(SshTarget target, CancellationToken ct) =>
        target.Key is { } key
            ? Task.Run<IReadOnlyList<IPrivateKeySource>?>(() => Ssh.SshKeys.Sources(key), ct)
            : Task.FromResult<IReadOnlyList<IPrivateKeySource>?>(null);

    /// <param name="keys">Chiavi già aperte con <see cref="KeysAsync"/>; se mancano si aprono qui.</param>
    public static Renci.SshNet.ConnectionInfo Create(SshTarget target, Action<string?>? notice = null, IReadOnlyList<IPrivateKeySource>? keys = null)
    {
        var methods = new List<AuthenticationMethod>();
        if (target.Key is { } key)
        {
            methods.Add(new PrivateKeyAuthenticationMethod(target.User, [.. keys ?? Ssh.SshKeys.Sources(key)]));
        }

        if (target.Key is null || target.Password.Length > 0)
        {
            var keyboard = new KeyboardInteractiveAuthenticationMethod(target.User);
            keyboard.AuthenticationPrompt += (_, e) =>
            {
                notice?.Invoke(e.Instruction);
                foreach (var prompt in e.Prompts)
                {
                    notice?.Invoke(ServerNotice.BeforePrompt(prompt.Request));
                    if (prompt.Request.Contains("password", StringComparison.OrdinalIgnoreCase))
                    {
                        prompt.Response = target.Password;
                    }
                }
            };
            methods.Add(new PasswordAuthenticationMethod(target.User, target.Password));
            methods.Add(keyboard);
        }

        var connection = new Renci.SshNet.ConnectionInfo(target.Host, target.Port, target.User, [.. methods])
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        if (notice is not null)
        {
            connection.AuthenticationBanner += (_, e) => notice(e.BannerMessage);
        }

        return connection;
    }

    /// <summary>Errori di collegamento SSH come messaggi per il tecnico.</summary>
    public static Exception Describe(Exception ex, SshTarget target) => ex switch
    {
        Ssh.SshKeyException or Ssh.SshAgentException => new RemoteFilesException(ex.Message, ex),
        SshAuthenticationException when target.Key is not null => new RemoteFilesException("Chiave SSH rifiutata dal server.", ex),
        SshAuthenticationException => new RemoteFilesException("Credenziali rifiutate dal server.", ex),
        SshConnectionException { DisconnectReason: Renci.SshNet.Messages.Transport.DisconnectReason.HostKeyNotVerifiable } =>
            new RemoteFilesException("Connessione annullata: chiave del server non accettata.", ex),
        System.Net.Sockets.SocketException => new RemoteFilesException($"{target.Host}:{target.Port} non raggiungibile: {ex.Message}", ex),
        SshException when ex.Message.Contains("Host key", StringComparison.OrdinalIgnoreCase) =>
            new RemoteFilesException("Connessione annullata: chiave del server non accettata.", ex),
        SshException when ex.Message.Contains("Subsystem", StringComparison.OrdinalIgnoreCase) =>
            new RemoteFilesException("Il server non ha SFTP attivo: usa SCP.", ex),
        SshException => new RemoteFilesException("Connessione non riuscita: " + ex.Message, ex),
        _ => ex,
    };
}

/// <summary>
/// Base di SFTP e SCP: un canale SSH a parte per i comandi sul server (elenchi con SCP, tutte le operazioni
/// con sudo). Con <see cref="Elevated"/> le operazioni passano da sudo, con la password dell'accesso; i file
/// da caricare passano da una cartella temporanea privata (mktemp -d) e vengono copiati da lì.
/// </summary>
public abstract class SshFiles(SshTarget target) : IRemoteFiles
{
    private readonly SemaphoreSlim _commandsGate = new(1, 1);
    private SshClient? _commands;
    private IReadOnlyList<IPrivateKeySource>? _keys;

    protected SshTarget Target => target;

    public abstract string Protocol { get; }

    public string HomeDirectory { get; protected set; } = "/";

    public virtual bool CanList => true;

    public virtual bool CanChangePermissions => true;

    public virtual bool CanElevate => true;

    /// <summary>
    /// Password per sudo: quella dell'accesso. Con l'accesso a chiave è vuota (sudo senza password, oppure la
    /// chiede la scheda prima di attivare Amministratore); resta solo in memoria.
    /// </summary>
    public string SudoPassword { get; set; } = target.Password;

    public bool Elevated { get; set; }

    public abstract Task ConnectAsync(CancellationToken ct);

    public abstract Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken ct);

    public abstract Task DownloadAsync(string path, Stream destination, Action<long>? progress, CancellationToken ct);

    public abstract Task UploadAsync(Stream source, string path, Action<long>? progress, CancellationToken ct);

    public abstract Task RenameAsync(string path, string newPath, CancellationToken ct);

    public abstract Task DeleteAsync(RemoteEntry entry, CancellationToken ct);

    public abstract Task CreateDirectoryAsync(string path, CancellationToken ct);

    public abstract Task ChangePermissionsAsync(string path, int mode, CancellationToken ct);

    public abstract Task<RemoteEntry?> StatAsync(string path, CancellationToken ct);

    /// <summary>Carica senza sudo: lo usa anche il caricamento con sudo, verso la cartella temporanea.</summary>
    protected abstract Task UploadAsUserAsync(Stream source, string path, Action<long>? progress, CancellationToken ct);

    protected async Task<SshClient> NewClientAsync(CancellationToken ct) => new(await LoginAsync(ct));

    /// <summary>Accesso per un nuovo collegamento: le chiavi si aprono una volta sola per la scheda.</summary>
    protected async Task<Renci.SshNet.ConnectionInfo> LoginAsync(CancellationToken ct)
    {
        try
        {
            if (target.Key is not null && _keys is null)
            {
                _keys = await SshLogin.KeysAsync(target, ct);
            }

            return SshLogin.Create(target, keys: _keys);
        }
        catch (Exception ex) when (ex is Ssh.SshKeyException or Ssh.SshAgentException)
        {
            throw SshLogin.Describe(ex, target);
        }
    }

    protected async Task<T> ConnectClientAsync<T>(T client, CancellationToken ct)
        where T : BaseClient
    {
        client.HostKeyReceived += (_, e) => e.CanTrust = target.TrustHostKey(e.FingerPrintSHA256);
        try
        {
            await client.ConnectAsync(ct);
            return client;
        }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or Ssh.SshAgentException or Ssh.SshKeyException)
        {
            client.Dispose();
            throw SshLogin.Describe(ex, target);
        }
    }

    private async Task<SshClient> CommandsAsync(CancellationToken ct)
    {
        await _commandsGate.WaitAsync(ct);
        try
        {
            if (_commands is { IsConnected: true } open)
            {
                return open;
            }

            _commands?.Dispose();
            _commands = await ConnectClientAsync(await NewClientAsync(ct), ct);
            return _commands;
        }
        finally
        {
            _commandsGate.Release();
        }
    }

    /// <summary>Script sul server (vedi <see cref="PosixShell"/>); con sudo la password va nell'input.</summary>
    protected async Task<(int? ExitStatus, string Output, string Error)> RunAsync(string script, IReadOnlyList<string> paths, bool sudo,
        CancellationToken ct, Stream? output = null, Action<long>? progress = null)
    {
        var client = await CommandsAsync(ct);
        using var command = client.CreateCommand(PosixShell.Command(script, paths, sudo));
        command.CommandTimeout = Timeout.InfiniteTimeSpan;
        var run = command.ExecuteAsync(ct);
        using (var input = command.CreateInputStream())
        {
            if (sudo)
            {
                await input.WriteAsync(Encoding.UTF8.GetBytes(SudoPassword + "\n"), ct);
            }
        }

        if (output is not null)
        {
            // Scarico con sudo: l'output del comando è il file, si copia mentre arriva.
            var buffer = new byte[64 * 1024];
            long total = 0;
            int read;
            while ((read = await command.OutputStream.ReadAsync(buffer, ct)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                total += read;
                progress?.Invoke(total);
            }
        }

        await run;
        return (command.ExitStatus, output is null ? command.Result : "", command.Error);
    }

    protected async Task<string> RunCheckedAsync(string script, IReadOnlyList<string> paths, bool sudo, CancellationToken ct)
    {
        var (exit, output, error) = await RunAsync(script, paths, sudo, ct);
        return exit == 0 ? output : throw new RemoteFilesException(PosixShell.Describe(exit, error, sudo));
    }

    // ------------------------------------------------------------------ operazioni con i comandi (SCP e sudo)

    protected async Task<IReadOnlyList<RemoteEntry>> ShellListAsync(string path, bool sudo, CancellationToken ct)
    {
        var (exit, output, error) = await RunAsync(PosixShell.ListScript, [path], sudo, ct);
        // find esce con 1 anche se un solo elemento non si legge: l'elenco vale se c'è qualcosa.
        if (exit != 0 && string.IsNullOrEmpty(output))
        {
            throw new RemoteFilesException(PosixShell.Describe(exit, error, sudo));
        }

        return PosixShell.ParseList(output, path);
    }

    protected async Task<RemoteEntry?> ShellStatAsync(string path, bool sudo, CancellationToken ct)
    {
        var (exit, output, _) = await RunAsync(PosixShell.StatScript, [path], sudo, ct);
        return exit == 0 ? PosixShell.ParseList(output, RemotePath.Parent(path) ?? "/").FirstOrDefault() : null;
    }

    protected async Task ShellDownloadAsync(string path, Stream destination, Action<long>? progress, bool sudo, CancellationToken ct)
    {
        var (exit, _, error) = await RunAsync("cat -- \"$p1\"", [path], sudo, ct, destination, progress);
        if (exit != 0)
        {
            throw new RemoteFilesException(PosixShell.Describe(exit, error, sudo));
        }
    }

    /// <summary>
    /// Carica con sudo: prima in una cartella temporanea privata dell'utente, poi sudo la copia al suo posto.
    /// Un file che esiste già conserva proprietario e permessi (cp scrive nel file esistente).
    /// </summary>
    protected async Task ElevatedUploadAsync(Stream source, string path, Action<long>? progress, CancellationToken ct)
    {
        var folder = (await RunCheckedAsync("mktemp -d", [], sudo: false, ct)).Trim();
        if (!folder.StartsWith('/'))
        {
            throw new RemoteFilesException("Il server non ha creato la cartella temporanea per il caricamento con sudo.");
        }

        try
        {
            var temporary = RemotePath.Combine(folder, "upload");
            await UploadAsUserAsync(source, temporary, progress, ct);
            await RunCheckedAsync("cp -- \"$p1\" \"$p2\"", [temporary, path], sudo: true, ct);
        }
        finally
        {
            await RunAsync("rm -rf -- \"$p1\"", [folder], sudo: false, CancellationToken.None);
        }
    }

    protected Task ShellRenameAsync(string path, string newPath, bool sudo, CancellationToken ct) =>
        RunCheckedAsync("mv -- \"$p1\" \"$p2\"", [path, newPath], sudo, ct);

    protected Task ShellDeleteAsync(string path, bool sudo, CancellationToken ct) =>
        RunCheckedAsync("rm -rf -- \"$p1\"", [path], sudo, ct);

    protected Task ShellCreateDirectoryAsync(string path, bool sudo, CancellationToken ct) =>
        RunCheckedAsync("mkdir -- \"$p1\"", [path], sudo, ct);

    protected Task ShellChangePermissionsAsync(string path, int mode, bool sudo, CancellationToken ct) =>
        RunCheckedAsync($"chmod {FilePermissions.ToOctal(mode)} -- \"$p1\"", [path], sudo, ct);

    public virtual async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        if (_commands is { } commands)
        {
            _commands = null;
            if (commands.IsConnected)
            {
                commands.Disconnect();
            }

            commands.Dispose();
        }

        _commandsGate.Dispose();
        await Task.CompletedTask;
    }
}
