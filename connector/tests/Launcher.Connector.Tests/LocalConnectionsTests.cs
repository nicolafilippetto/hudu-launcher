using System.Text;
using System.Text.Json;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Local;
using Launcher.Connector.Core.Serial;

namespace Launcher.Connector.Tests;

public sealed class LocalConnectionsTests : IDisposable
{
    private const string Prefix = "test1:";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hudu-local-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_dir, "connessioni.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    /// <summary>Protezione finta, reversibile, legata al contesto come quella vera.</summary>
    private sealed class FakeProtector : ISecretProtector
    {
        public string Prefix => LocalConnectionsTests.Prefix;

        public string Protect(string secret, string context) =>
            Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(context + "|" + secret));

        public string? Unprotect(string protectedText, string context)
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[Prefix.Length..]));
            return text.StartsWith(context + "|", StringComparison.Ordinal) ? text[(context.Length + 1)..] : null;
        }
    }

    private static LocalConnection Ssh(string name, Guid? folder = null) =>
        new(Guid.NewGuid(), name, ConnectionProtocol.Ssh, "192.0.2.10", 2222, folder, "admin");

    [Fact]
    public void Folders_and_connections_round_trip_through_the_file()
    {
        var protector = new FakeProtector();
        var folder = new LocalFolder(Guid.NewGuid(), "Laboratorio");
        var sub = new LocalFolder(Guid.NewGuid(), "Rack A", folder.Id, Expanded: false);
        var ssh = Ssh("switch-01", sub.Id);
        ssh = ssh with { Password = protector.Protect("Segreta-1", ssh.Id.ToString()) };
        var serial = new LocalConnection(Guid.NewGuid(), "Console", ConnectionProtocol.Serial, "COM5",
            Serial: new SerialOptions("COM5", 115200, DeviceKey: @"USB\VID_0403&PID_6001\X"));
        var web = new LocalConnection(Guid.NewGuid(), "NAS", ConnectionProtocol.Https, "https://192.0.2.20:5001/", Notes: "pannello");

        var book = LocalConnectionBook.Empty.SaveFolder(folder).SaveFolder(sub).Save(ssh).Save(serial).Save(web);
        LocalConnectionFile.Save(FilePath, book);
        var text = File.ReadAllText(FilePath);
        Assert.DoesNotContain("Segreta-1", text, StringComparison.Ordinal);
        Assert.Contains("\"ssh\"", text, StringComparison.OrdinalIgnoreCase);

        var loaded = LocalConnectionFile.Load(FilePath, Prefix);
        Assert.Empty(loaded.Warnings);
        Assert.False(loaded.ReadOnly);
        Assert.Null(loaded.Problem);
        Assert.Equal(2, loaded.Book.Folders.Count);
        Assert.Equal(3, loaded.Book.Connections.Count);
        Assert.Equal("Laboratorio / Rack A", loaded.Book.PathOf(sub.Id));
        Assert.False(loaded.Book.Folder(sub.Id)!.Expanded);

        var back = loaded.Book.Connection(ssh.Id)!;
        Assert.Equal("Segreta-1", protector.Unprotect(back.Password!, back.Id.ToString()));
        // Il testo cifrato di una connessione non apre un'altra connessione.
        Assert.Null(protector.Unprotect(back.Password!, Guid.NewGuid().ToString()));

        var info = back.ToConnectionInfo("Segreta-1", loaded.Book.PathOf(back.FolderId));
        Assert.Equal("switch-01", info.Name);
        Assert.Equal("Laboratorio / Rack A", info.Company);
        Assert.Equal(new TargetInfo("192.0.2.10", 2222), info.Target);
        Assert.Equal("Segreta-1", info.Credential?.Password);
        Assert.Null(info.Gateway);

        var serialInfo = loaded.Book.Connection(serial.Id)!.ToConnectionInfo(null, LocalConnectionBook.RootName);
        Assert.Equal(ConnectionProtocol.Serial, serialInfo.Protocol);
        Assert.Equal("Console", serialInfo.Name);
        Assert.Equal(115200, serialInfo.Serial?.BaudRate);

        var webInfo = loaded.Book.Connection(web.Id)!.ToConnectionInfo(null, LocalConnectionBook.RootName);
        Assert.Equal("https://192.0.2.20:5001/", webInfo.Web?.Url);
    }

    [Fact]
    public void Plain_text_passwords_in_the_file_are_dropped()
    {
        var ssh = Ssh("router") with { Password = "in-chiaro" };
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, LocalConnectionFile.Serialize(new LocalConnectionBook([], [ssh])));

        var loaded = LocalConnectionFile.Load(FilePath, Prefix);
        Assert.Null(loaded.Book.Connections.Single().Password);
        Assert.Contains(loaded.Warnings, w => w.Contains("non cifrata", StringComparison.Ordinal));
    }

    [Fact]
    public void Invalid_entries_are_dropped_and_orphans_go_to_the_root()
    {
        var a = new LocalFolder(Guid.NewGuid(), "A");
        var b = new LocalFolder(Guid.NewGuid(), "B", a.Id);
        var loopA = new LocalFolder(Guid.NewGuid(), "Ciclo 1");
        var loopB = new LocalFolder(Guid.NewGuid(), "Ciclo 2", loopA.Id);
        loopA = loopA with { ParentId = loopB.Id };
        var orphan = new LocalFolder(Guid.NewGuid(), "Orfana", Guid.NewGuid());
        var good = Ssh("ok", b.Id);
        var lost = Ssh("persa", Guid.NewGuid());
        var duplicate = good with { Name = "doppia" };
        var badAddress = Ssh("indirizzo") with { Address = "non valido!" };
        var badProtocol = Ssh("winbox") with { Protocol = ConnectionProtocol.Winbox };
        var badSerial = new LocalConnection(Guid.NewGuid(), "COM", ConnectionProtocol.Serial, "COM1;calc", Serial: new SerialOptions("COM1;calc"));
        var noName = Ssh("  ");

        var warnings = new List<string>();
        var book = LocalConnectionBook.Normalize(
            new LocalConnectionBook([a, b, loopA, loopB, orphan, a], [good, lost, duplicate, badAddress, badProtocol, badSerial, noName]),
            Prefix, warnings);

        Assert.Equal(5, book.Folders.Count);
        Assert.Equal(a.Id, book.Folder(b.Id)!.ParentId);
        Assert.Null(book.Folder(orphan.Id)!.ParentId);
        Assert.True(book.Folder(loopA.Id)!.ParentId is null || book.Folder(loopB.Id)!.ParentId is null);
        Assert.Equal(["ok", "persa"], book.Connections.Select(c => c.Name).Order().ToArray());
        Assert.Null(book.Connection(lost.Id)!.FolderId);
        Assert.NotEmpty(warnings);
    }

    [Fact]
    public void A_folder_cannot_be_moved_inside_itself()
    {
        var a = new LocalFolder(Guid.NewGuid(), "A");
        var b = new LocalFolder(Guid.NewGuid(), "B", a.Id);
        var book = LocalConnectionBook.Empty.SaveFolder(a).SaveFolder(b);

        Assert.Throws<ArgumentException>(() => book.Move(a.Id, b.Id));
        Assert.Throws<ArgumentException>(() => book.Move(a.Id, a.Id));
        Assert.Null(book.Move(b.Id, null).Folder(b.Id)!.ParentId);
    }

    [Fact]
    public void Deleting_a_folder_removes_its_content()
    {
        var a = new LocalFolder(Guid.NewGuid(), "A");
        var b = new LocalFolder(Guid.NewGuid(), "B", a.Id);
        var other = new LocalFolder(Guid.NewGuid(), "Altro");
        var book = LocalConnectionBook.Empty.SaveFolder(a).SaveFolder(b).SaveFolder(other)
            .Save(Ssh("1", a.Id)).Save(Ssh("2", b.Id)).Save(Ssh("3", other.Id)).Save(Ssh("4"));

        Assert.Equal((1, 2), book.CountInside(a.Id));
        var after = book.Delete(a.Id);
        Assert.Single(after.Folders);
        Assert.Equal(["3", "4"], after.Connections.Select(c => c.Name).Order().ToArray());
    }

    [Fact]
    public void Duplicates_never_copy_the_password()
    {
        var ssh = Ssh("server") with { Password = Prefix + "abc" };
        var book = LocalConnectionBook.Empty.Save(ssh).Duplicate(ssh.Id, out var copy);

        Assert.NotNull(copy);
        Assert.NotEqual(ssh.Id, copy.Id);
        Assert.Equal("server (copia)", copy.Name);
        Assert.Null(copy.Password);
        Assert.Equal(2, book.Connections.Count);
    }

    [Fact]
    public void Search_matches_name_address_user_and_folder()
    {
        var lab = new LocalFolder(Guid.NewGuid(), "Laboratorio");
        var book = LocalConnectionBook.Empty.SaveFolder(lab)
            .Save(Ssh("switch-core", lab.Id))
            .Save(new LocalConnection(Guid.NewGuid(), "Firewall", ConnectionProtocol.Https, "fw.example.com"))
            .Save(new LocalConnection(Guid.NewGuid(), "Console", ConnectionProtocol.Serial, "COM3", Serial: new SerialOptions("COM3")));

        Assert.Equal(["switch-core"], book.Search("laboratorio").Select(c => c.Name).ToArray());
        Assert.Equal(["Firewall"], book.Search("example").Select(c => c.Name).ToArray());
        Assert.Equal(["switch-core"], book.Search("admin 2222").Select(c => c.Name).ToArray());
        Assert.Equal(["Console"], book.Search("com3 seriale").Select(c => c.Name).ToArray());
        Assert.Empty(book.Search("nulla"));
    }

    [Fact]
    public void Invalid_saves_are_refused()
    {
        Assert.Throws<ArgumentException>(() => LocalConnectionBook.Empty.Save(Ssh("")));
        Assert.Throws<ArgumentException>(() => LocalConnectionBook.Empty.Save(Ssh(new string('x', 200))));
        Assert.Throws<ArgumentException>(() => LocalConnectionBook.Empty.Save(Ssh("a\u0007b")));
        Assert.Throws<ArgumentException>(() => LocalConnectionBook.Empty.Save(Ssh("x") with { Address = "https://user:pw@192.0.2.1/", Protocol = ConnectionProtocol.Https }));
        Assert.Throws<ArgumentException>(() => LocalConnectionBook.Empty.Save(Ssh("x", Guid.NewGuid())));
        Assert.Throws<ArgumentException>(() => LocalConnectionBook.Empty.SaveFolder(new LocalFolder(Guid.NewGuid(), " ")));
    }

    [Fact]
    public void A_damaged_file_is_set_aside_and_the_backup_is_used()
    {
        var book = LocalConnectionBook.Empty.Save(Ssh("prima"));
        LocalConnectionFile.Save(FilePath, book);
        LocalConnectionFile.Save(FilePath, book.Save(Ssh("seconda")));
        Assert.True(File.Exists(FilePath + ".bak"));

        File.WriteAllText(FilePath, "{ rotto");
        var loaded = LocalConnectionFile.Load(FilePath, Prefix);

        Assert.Equal(["prima"], loaded.Book.Connections.Select(c => c.Name).ToArray());
        Assert.NotNull(loaded.Problem);
        Assert.Single(Directory.GetFiles(_dir, "connessioni.json.illeggibile-*"));
        Assert.Equal("{ rotto", File.ReadAllText(Directory.GetFiles(_dir, "connessioni.json.illeggibile-*").Single()));
    }

    [Fact]
    public void Files_from_a_newer_launcher_are_read_only()
    {
        Directory.CreateDirectory(_dir);
        var text = LocalConnectionFile.Serialize(LocalConnectionBook.Empty.Save(Ssh("nuova")))
            .Replace("\"version\": 1", "\"version\": 99", StringComparison.Ordinal);
        File.WriteAllText(FilePath, text);

        var loaded = LocalConnectionFile.Load(FilePath, Prefix);
        Assert.True(loaded.ReadOnly);
        Assert.Single(loaded.Book.Connections);
    }

    [Fact]
    public void Other_json_files_are_not_accepted()
    {
        Assert.Throws<JsonException>(() => LocalConnectionFile.Parse("{\"format\":\"altro\",\"version\":1}", Prefix));
        Assert.Throws<JsonException>(() => LocalConnectionFile.Parse("null", Prefix));
    }

    [Fact]
    public void A_missing_file_means_an_empty_tree()
    {
        var loaded = LocalConnectionFile.Load(FilePath, Prefix);
        Assert.Empty(loaded.Book.Connections);
        Assert.Null(loaded.Problem);
    }

    [Fact]
    public void Display_shows_the_port_only_when_not_default()
    {
        Assert.Equal("192.0.2.10:2222", Ssh("a").Display);
        Assert.Equal("192.0.2.10", (Ssh("a") with { Port = 22 }).Display);
        Assert.Equal("COM5 9600 8N1", new LocalConnection(Guid.NewGuid(), "c", ConnectionProtocol.Serial, "COM5", Serial: new SerialOptions("COM5")).Display);
    }

    [Fact]
    public void A_password_can_hold_one_copy_per_pc()
    {
        var first = LocalPasswordCopies.Add(null, "test1:PC-A");
        var both = LocalPasswordCopies.Add(first, "test1:PC-B");

        Assert.Equal("test1:PC-A test1:PC-B", both);
        Assert.Equal(both, LocalPasswordCopies.Add(both, "test1:PC-B"));
        Assert.True(LocalPasswordCopies.IsValid(both, [Prefix]));
        Assert.False(LocalPasswordCopies.IsValid("test1:PC-A in-chiaro", [Prefix]));
        Assert.False(LocalPasswordCopies.IsValid("test1:", [Prefix]));
        Assert.Throws<ArgumentException>(() => LocalPasswordCopies.Add(both, "test1:con spazio"));

        var many = Enumerable.Range(0, 12).Aggregate((string?)null, (s, i) => LocalPasswordCopies.Add(s, "test1:PC-" + i));
        var copies = LocalPasswordCopies.Split(many);
        Assert.Equal(LocalPasswordCopies.MaxCopies, copies.Count);
        Assert.Equal("test1:PC-11", copies[^1]);
        Assert.DoesNotContain("test1:PC-0", copies);
    }

    [Fact]
    public void Copies_survive_the_file_and_a_plain_copy_drops_the_password()
    {
        var good = Ssh("uno") with { Password = "test1:PC-A test1:PC-B" };
        var bad = Ssh("due") with { Password = "test1:PC-A segreta" };
        LocalConnectionFile.Save(FilePath, LocalConnectionBook.Empty.Save(good).Save(bad));

        var loaded = LocalConnectionFile.Load(FilePath, Prefix);

        Assert.Equal(good.Password, loaded.Book.Connection(good.Id)!.Password);
        Assert.Null(loaded.Book.Connection(bad.Id)!.Password);
        Assert.DoesNotContain("segreta", LocalConnectionFile.Serialize(loaded.Book), StringComparison.Ordinal);
    }

    [Fact]
    public void Rereading_a_changed_file_has_no_side_effects()
    {
        var book = LocalConnectionBook.Empty.Save(Ssh("uno"));
        var written = LocalConnectionFile.Save(FilePath, book);
        Assert.Equal(written, LocalConnectionFile.Fingerprint(FilePath));

        // Un altro PC aggiunge una connessione (OneDrive): si rilegge con un'impronta nuova.
        LocalConnectionFile.Save(FilePath, book.Save(Ssh("due")));
        var reread = LocalConnectionFile.TryRead(FilePath, [Prefix], out var fingerprint);
        Assert.NotNull(reread);
        Assert.Equal(2, reread.Book.Connections.Count);
        Assert.NotEqual(written, fingerprint);
        Assert.Equal(LocalConnectionFile.Fingerprint(FilePath), fingerprint);

        // A metà della sincronizzazione: niente rilettura e il file resta dov'è.
        File.WriteAllText(FilePath, "{\"format\":\"hudu-launcher-conn");
        Assert.Null(LocalConnectionFile.TryRead(FilePath, [Prefix], out _));
        Assert.True(File.Exists(FilePath));
        Assert.Empty(Directory.GetFiles(_dir, "*.illeggibile-*"));

        File.Delete(FilePath);
        Assert.Null(LocalConnectionFile.TryRead(FilePath, [Prefix], out _));
        Assert.Null(LocalConnectionFile.Fingerprint(FilePath));
    }
}
