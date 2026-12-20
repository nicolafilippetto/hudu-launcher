using System.Diagnostics;
using System.Net.Security;
using System.Text;
using Launcher.Connector.Core.Files;

namespace Launcher.Connector.Tests;

public sealed class PosixShellTests
{
    [Fact]
    public void Paths_travel_in_base64_and_never_appear_in_the_command()
    {
        var path = "/tmp/a'b $(id) `id` \"c\"\\n";
        var command = PosixShell.Command("ls -- \"$p1\"", [path]);

        Assert.StartsWith("sh -c '", command, StringComparison.Ordinal);
        Assert.EndsWith("ls -- \"$p1\"'", command, StringComparison.Ordinal);
        Assert.DoesNotContain("$(id)", command, StringComparison.Ordinal);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(path)), command, StringComparison.Ordinal);
        // Fuori dagli apici dello script ci sono solo sh e, con sudo, le sue opzioni.
        Assert.Equal(2, command.Count(c => c == '\''));
    }

    [Fact]
    public void Sudo_reads_the_password_from_input_and_always_asks_it()
    {
        var command = PosixShell.Command("mkdir -- \"$p1\"", ["/etc/x"], sudo: true);
        Assert.StartsWith("sudo -S -k -p '' sh -c '", command, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("echo 'x'")]
    [InlineData("echo a\necho b")]
    [InlineData("printf \\n")]
    [InlineData("echo \\")]
    public void Rejects_scripts_that_would_break_the_quoting(string script) =>
        Assert.Throws<ArgumentException>(() => PosixShell.Command(script, []));

    [Fact]
    public void The_listing_script_is_accepted() => Assert.NotNull(PosixShell.Command(PosixShell.ListScript, ["/"]));

    [Fact]
    public void Commands_decode_any_path_in_a_real_shell()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && File.Exists("/bin/sh"), "Serve una shell POSIX");
        string[] paths = ["/tmp/a'b $(id) `id`", "/tmp/spazi  e \"virgolette\"", "/tmp/è-ü-\\n-*?"];
        var command = PosixShell.Command("printf \"%s|%s|%s\" \"$p1\" \"$p2\" \"$p3\"", paths);

        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(command);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        Assert.Equal(0, process.ExitCode);
        Assert.Equal(string.Join('|', paths), output);
    }

    [Fact]
    public void Parses_the_find_listing()
    {
        var output = "d/d/4096/1700000000.5/755/root/etc\0f/f/12/1700000000/644/prova/nome con spazi.txt\0"
            + "l/d/7/1700000000/777/root/link\0l/N/7/1700000000/777/root/rotto\0";
        var entries = PosixShell.ParseList(output, "/home/prova");

        Assert.Equal(4, entries.Count);
        Assert.True(entries[0].IsDirectory);
        Assert.Equal("/home/prova/etc", entries[0].Path);
        Assert.Equal(0, entries[0].Size);
        Assert.Equal("rwxr-xr-x", entries[0].Permissions);
        Assert.Equal("root", entries[0].Owner);
        Assert.Equal("nome con spazi.txt", entries[1].Name);
        Assert.Equal(12, entries[1].Size);
        Assert.Equal("rw-r--r--", entries[1].Permissions);
        Assert.True(entries[2] is { IsLink: true, IsDirectory: true });
        Assert.True(entries[3] is { IsLink: true, IsDirectory: false });
    }

    [Fact]
    public void Parses_the_state_of_a_single_path()
    {
        var entry = Assert.Single(PosixShell.ParseList("f/f/3/1700000000/600/root//etc/shadow\0", "/etc"));
        Assert.Equal("shadow", entry.Name);
        Assert.Equal("/etc/shadow", entry.Path);
    }

    [Fact]
    public void Ignores_incomplete_records() => Assert.Empty(PosixShell.ParseList("f/f/3\0\0garbage", "/"));

    [Theory]
    [InlineData("[sudo] password for prova: Sorry, try again.", true, "password")]
    [InlineData("prova is not in the sudoers file.", true, "sudo")]
    [InlineData("sudo: sorry, you must have a tty to run sudo", true, "terminale")]
    [InlineData("find: unknown predicate `-printf'", false, "GNU find")]
    [InlineData("mkdir: cannot create directory '/etc/x': Permission denied", false, "Amministratore")]
    [InlineData("rm: cannot remove '/x': No such file or directory", false, "non esiste")]
    public void Describes_errors_for_the_technician(string error, bool sudo, string expected) =>
        Assert.Contains(expected, PosixShell.Describe(1, error, sudo), StringComparison.Ordinal);

    [Fact]
    public void Describes_a_missing_base64() =>
        Assert.Contains("base64", PosixShell.Describe(PosixShell.DecodeFailed, "", false), StringComparison.Ordinal);
}

public sealed class RemotePathTests
{
    [Theory]
    [InlineData("/", "etc", "/etc")]
    [InlineData("/home/prova", "a b", "/home/prova/a b")]
    [InlineData("/home/prova/", "x", "/home/prova/x")]
    public void Combines(string directory, string name, string expected) => Assert.Equal(expected, RemotePath.Combine(directory, name));

    [Theory]
    [InlineData("/home/prova", "/home")]
    [InlineData("/home", "/")]
    [InlineData("/home/", "/")]
    [InlineData("/", null)]
    public void Finds_the_parent(string path, string? expected) => Assert.Equal(expected, RemotePath.Parent(path));

    [Theory]
    [InlineData("file.txt", true)]
    [InlineData("con spazi e 'apici'", true)]
    [InlineData("a/b", false)]
    [InlineData("..", false)]
    [InlineData(".", false)]
    [InlineData(" ", false)]
    [InlineData("a\nb", false)]
    public void Validates_names(string name, bool valid) => Assert.Equal(valid, RemotePath.IsValidName(name));

    [Theory]
    [InlineData(420, "rw-r--r--", "644")]
    [InlineData(493, "rwxr-xr-x", "755")]
    [InlineData(0, "---------", "000")]
    [InlineData(2541, "rwxr-xr-x", "4755")]
    public void Formats_permissions(int mode, string text, string octal)
    {
        Assert.Equal(text, FilePermissions.ToText(mode));
        Assert.Equal(octal, FilePermissions.ToOctal(mode));
    }

    [Theory]
    [InlineData("644", 420)]
    [InlineData("0755", 493)]
    [InlineData("4755", 2541)]
    [InlineData("8", null)]
    [InlineData("rwx", null)]
    [InlineData("77777", null)]
    [InlineData("", null)]
    public void Parses_octal_permissions(string text, int? expected) => Assert.Equal(expected, FilePermissions.ParseOctal(text));

    [Theory]
    [InlineData("normale.txt", "normale.txt")]
    [InlineData("a:b*c?.log", "a_b_c_.log")]
    [InlineData("..\\..\\windows", ".._.._windows")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("COM1", "_COM1")]
    [InlineData("console", "console")]
    [InlineData("finisce con punto.", "finisce con punto")]
    [InlineData("...", "_")]
    public void Makes_names_valid_on_windows(string remote, string local) => Assert.Equal(local, FileTransfers.LocalName(remote));

    [Fact]
    public void Explains_invalid_certificates()
    {
        Assert.Contains("autofirmato", FtpFiles.CertificateProblem(SslPolicyErrors.RemoteCertificateChainErrors), StringComparison.Ordinal);
        Assert.Contains("nome", FtpFiles.CertificateProblem(SslPolicyErrors.RemoteCertificateNameMismatch), StringComparison.Ordinal);
    }
}

public sealed class FileTransfersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hl-transfer-" + Guid.NewGuid().ToString("N"));

    public FileTransfersTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Uploads_folders_and_asks_once_for_existing_files()
    {
        var local = Path.Combine(_root, "dati");
        Directory.CreateDirectory(Path.Combine(local, "sub"));
        await File.WriteAllTextAsync(Path.Combine(local, "a.txt"), "A", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(local, "sub", "b.txt"), "BB", TestContext.Current.CancellationToken);
        var server = new FakeFiles();
        var plan = FileTransfers.PlanUpload([local], "/srv");

        Assert.Equal(3, plan.Sum(item => item.Size));
        await new TransferRun(server, plan).UploadAsync(TestContext.Current.CancellationToken);
        Assert.Equal("BB", server.Text("/srv/dati/sub/b.txt"));
        Assert.Contains("/srv/dati/sub", server.Directories);

        var asked = new List<string>();
        var again = new TransferRun(server, plan)
        {
            AskOverwrite = name =>
            {
                asked.Add(name);
                return Task.FromResult(OverwriteChoice.SkipAll);
            },
        };
        await again.UploadAsync(TestContext.Current.CancellationToken);
        Assert.Single(asked);
        Assert.Equal(2, again.Skipped);
        Assert.Equal(0, again.Copied);
    }

    [Fact]
    public async Task Downloads_folders_with_names_valid_on_the_pc()
    {
        var server = new FakeFiles();
        server.Directories.Add("/srv/log");
        server.Files["/srv/log/a:b.txt"] = "uno"u8.ToArray();
        server.Directories.Add("/srv/log/vecchi");
        server.Files["/srv/log/vecchi/c.txt"] = "tre"u8.ToArray();
        var entries = new[] { new RemoteEntry("log", "/srv/log", true, 0, null) };

        var plan = await FileTransfers.PlanDownloadAsync(server, entries, _root, TestContext.Current.CancellationToken);
        long last = 0;
        await new TransferRun(server, plan) { Progress = p => last = p.Done }.DownloadAsync(TestContext.Current.CancellationToken);

        Assert.Equal("uno", await File.ReadAllTextAsync(Path.Combine(_root, "log", "a_b.txt"), TestContext.Current.CancellationToken));
        Assert.Equal("tre", await File.ReadAllTextAsync(Path.Combine(_root, "log", "vecchi", "c.txt"), TestContext.Current.CancellationToken));
        Assert.Equal(6, last);
    }

    [Fact]
    public async Task A_failed_download_leaves_no_partial_file()
    {
        var server = new FakeFiles { FailDownloads = true };
        server.Files["/srv/x.bin"] = new byte[100];
        var plan = await FileTransfers.PlanDownloadAsync(server, [new RemoteEntry("x.bin", "/srv/x.bin", false, 100, null)], _root,
            TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<RemoteFilesException>(() => new TransferRun(server, plan).DownloadAsync(TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(_root, "x.bin")));
    }

    [Fact]
    public async Task Does_not_write_through_a_folder_link_already_on_the_pc()
    {
        var elsewhere = Path.Combine(_root, "altrove");
        var target = Path.Combine(_root, "scaricati");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(Path.Combine(target, "log"), elsewhere);
        var server = new FakeFiles();
        server.Directories.Add("/srv/log");
        server.Files["/srv/log/a.txt"] = "uno"u8.ToArray();
        var plan = await FileTransfers.PlanDownloadAsync(server, [new RemoteEntry("log", "/srv/log", true, 0, null)], target,
            TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<RemoteFilesException>(() => new TransferRun(server, plan).DownloadAsync(TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(elsewhere));
    }

    [Fact]
    public async Task Does_not_overwrite_the_target_of_a_file_link()
    {
        var elsewhere = Path.Combine(_root, "importante.txt");
        File.WriteAllText(elsewhere, "originale");
        var target = Path.Combine(_root, "scaricati");
        Directory.CreateDirectory(target);
        File.CreateSymbolicLink(Path.Combine(target, "x.txt"), elsewhere);
        File.CreateSymbolicLink(Path.Combine(target, "y.txt"), Path.Combine(_root, "non-esiste.txt"));
        var server = new FakeFiles();
        server.Files["/srv/x.txt"] = "nuovo"u8.ToArray();
        server.Files["/srv/y.txt"] = "nuovo"u8.ToArray();

        foreach (var name in new[] { "x.txt", "y.txt" })
        {
            var plan = await FileTransfers.PlanDownloadAsync(server, [new RemoteEntry(name, "/srv/" + name, false, 5, null)], target,
                TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<RemoteFilesException>(() => new TransferRun(server, plan).DownloadAsync(TestContext.Current.CancellationToken));
        }

        Assert.Equal("originale", File.ReadAllText(elsewhere));
        Assert.False(File.Exists(Path.Combine(_root, "non-esiste.txt")));
    }

    [Fact]
    public async Task Does_not_follow_links_to_folders_inside_a_download()
    {
        var server = new FakeFiles();
        server.Directories.Add("/srv/a");
        server.Links.Add("/srv/a/giro");
        var plan = await FileTransfers.PlanDownloadAsync(server, [new RemoteEntry("a", "/srv/a", true, 0, null)], _root,
            TestContext.Current.CancellationToken);

        Assert.Single(plan);
    }

    /// <summary>Server in memoria.</summary>
    private sealed class FakeFiles : IRemoteFiles
    {
        public HashSet<string> Directories { get; } = ["/", "/srv"];

        public Dictionary<string, byte[]> Files { get; } = [];

        /// <summary>Link a cartelle (puntano a "/srv": seguirli girerebbe in tondo).</summary>
        public HashSet<string> Links { get; } = [];

        public bool FailDownloads { get; init; }

        public string Protocol => "Prova";

        public string HomeDirectory => "/";

        public bool CanList => true;

        public bool CanChangePermissions => false;

        public bool CanElevate => false;

        public bool Elevated { get; set; }

        public string Text(string path) => Encoding.UTF8.GetString(Files[path]);

        public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken ct)
        {
            if (!Directories.Contains(path))
            {
                throw new RemoteFilesException("Il file o la cartella non esiste.");
            }

            var children = Directories.Where(d => RemotePath.Parent(d) == path && d != path)
                .Select(d => new RemoteEntry(RemotePath.Name(d), d, true, 0, null))
                .Concat(Links.Where(l => RemotePath.Parent(l) == path).Select(l => new RemoteEntry(RemotePath.Name(l), l, true, 0, null, IsLink: true)))
                .Concat(Files.Where(f => RemotePath.Parent(f.Key) == path)
                    .Select(f => new RemoteEntry(RemotePath.Name(f.Key), f.Key, false, f.Value.Length, null)));
            return Task.FromResult<IReadOnlyList<RemoteEntry>>([.. children]);
        }

        public async Task DownloadAsync(string path, Stream destination, Action<long>? progress, CancellationToken ct)
        {
            await destination.WriteAsync(Files[path].AsMemory(0, FailDownloads ? 10 : Files[path].Length), ct);
            if (FailDownloads)
            {
                throw new RemoteFilesException("Connessione chiusa.");
            }

            progress?.Invoke(Files[path].Length);
        }

        public async Task UploadAsync(Stream source, string path, Action<long>? progress, CancellationToken ct)
        {
            using var copy = new MemoryStream();
            await source.CopyToAsync(copy, ct);
            Files[path] = copy.ToArray();
            progress?.Invoke(copy.Length);
        }

        public Task RenameAsync(string path, string newPath, CancellationToken ct) => throw new NotSupportedException();

        public Task DeleteAsync(RemoteEntry entry, CancellationToken ct) => throw new NotSupportedException();

        public Task CreateDirectoryAsync(string path, CancellationToken ct)
        {
            Directories.Add(path);
            return Task.CompletedTask;
        }

        public Task ChangePermissionsAsync(string path, int mode, CancellationToken ct) => throw new NotSupportedException();

        public Task<RemoteEntry?> StatAsync(string path, CancellationToken ct) => Task.FromResult<RemoteEntry?>(null);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
