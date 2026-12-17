using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Local;

namespace Launcher.Connector.Tests;

public sealed class LocalExportTests
{
    private const string Phrase = "frase-di-prova-lunga";

    // Pochi passaggi per non rallentare i test: il minimo accettato.
    private const int FastIterations = LocalConnectionExport.MinIterations;

    private static LocalConnection Ssh(string name, Guid? folder = null, string? password = null) =>
        new(Guid.NewGuid(), name, ConnectionProtocol.Ssh, "192.0.2.10", 2222, folder, "admin", password, LastUsedAt: DateTimeOffset.UtcNow);

    private static (LocalConnectionBook Book, LocalFolder Folder, LocalFolder Sub, LocalConnection A, LocalConnection B, LocalConnection Outside) Sample()
    {
        var folder = new LocalFolder(Guid.NewGuid(), "Laboratorio");
        var sub = new LocalFolder(Guid.NewGuid(), "Rack A", folder.Id);
        var a = Ssh("switch-01", sub.Id, "dpapi1:AAAA");
        var b = Ssh("router-01", folder.Id);
        var outside = Ssh("altro", null, "dpapi1:BBBB");
        var book = LocalConnectionBook.Empty.SaveFolder(folder).SaveFolder(sub).Save(a).Save(b).Save(outside);
        return (book, folder, sub, a, b, outside);
    }

    [Fact]
    public void Portal_cipher_round_trips_and_is_bound_to_vault_and_connection()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var id = Guid.NewGuid().ToString();
        var text = PortalSecretCipher.Protect(key, "vault-1", "Segreta-1", id);

        Assert.StartsWith(PortalSecretCipher.Prefix, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Segreta", text, StringComparison.Ordinal);
        Assert.Equal("Segreta-1", PortalSecretCipher.Unprotect(key, "vault-1", text, id));
        Assert.NotEqual(text, PortalSecretCipher.Protect(key, "vault-1", "Segreta-1", id));

        Assert.Null(PortalSecretCipher.Unprotect(key, "vault-1", text, Guid.NewGuid().ToString()));
        Assert.Null(PortalSecretCipher.Unprotect(key, "vault-2", text, id));
        Assert.Null(PortalSecretCipher.Unprotect(RandomNumberGenerator.GetBytes(32), "vault-1", text, id));
        Assert.Null(PortalSecretCipher.Unprotect(key, "vault-1", "dpapi1:" + text[PortalSecretCipher.Prefix.Length..], id));
        Assert.Null(PortalSecretCipher.Unprotect(key, "vault-1", PortalSecretCipher.Prefix + "non base64!", id));

        var bytes = Convert.FromBase64String(text[PortalSecretCipher.Prefix.Length..]);
        bytes[^1] ^= 1;
        Assert.Null(PortalSecretCipher.Unprotect(key, "vault-1", PortalSecretCipher.Prefix + Convert.ToBase64String(bytes), id));
        Assert.Throws<ArgumentException>(() => PortalSecretCipher.Protect(new byte[16], "vault-1", "x", id));
    }

    [Fact]
    public void Both_protection_prefixes_survive_the_local_file()
    {
        var a = Ssh("uno", password: "dpapi1:AAAA");
        var b = Ssh("due", password: PortalSecretCipher.Prefix + "BBBB");
        var c = Ssh("tre", password: "in-chiaro");
        var text = LocalConnectionFile.Serialize(LocalConnectionBook.Empty.Save(a).Save(b).Save(c));

        var loaded = LocalConnectionFile.Parse(text, ["dpapi1:", PortalSecretCipher.Prefix]);

        Assert.Equal("dpapi1:AAAA", loaded.Book.Connection(a.Id)!.Password);
        Assert.Equal(PortalSecretCipher.Prefix + "BBBB", loaded.Book.Connection(b.Id)!.Password);
        Assert.Null(loaded.Book.Connection(c.Id)!.Password);
    }

    [Fact]
    public void Plain_export_never_contains_passwords()
    {
        var (book, _, _, a, _, _) = Sample();

        var text = LocalConnectionExport.Create(book);

        Assert.DoesNotContain("dpapi1:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("lastUsedAt", text, StringComparison.Ordinal);
        Assert.False(LocalConnectionExport.IsEncrypted(text));
        var content = LocalConnectionExport.Open(text, null, []);
        Assert.Empty(content.Passwords);
        Assert.Equal(3, content.Book.Connections.Count);
        Assert.Equal("Rack A", content.Book.PathOf(content.Book.Connection(a.Id)!.FolderId).Split(" / ")[^1]);
    }

    [Fact]
    public void Encrypted_export_hides_everything_and_round_trips_with_the_phrase()
    {
        var (book, _, _, a, b, _) = Sample();
        var passwords = new Dictionary<Guid, string> { [a.Id] = "Segreta-1", [Guid.NewGuid()] = "estranea" };

        var text = LocalConnectionExport.Create(book, passwords, Phrase, FastIterations);

        Assert.True(LocalConnectionExport.IsEncrypted(text));
        foreach (var hidden in new[] { "Segreta-1", "switch-01", "192.0.2.10", "Laboratorio", "admin" })
        {
            Assert.DoesNotContain(hidden, text, StringComparison.Ordinal);
        }

        var content = LocalConnectionExport.Open(text, Phrase, []);
        Assert.Equal(3, content.Book.Connections.Count);
        Assert.Equal("Segreta-1", Assert.Single(content.Passwords).Value);
        Assert.Equal(a.Id, content.Passwords.Keys.Single());
        Assert.All(content.Book.Connections, c => Assert.Null(c.Password));
        Assert.Equal(b.Address, content.Book.Connection(b.Id)!.Address);
    }

    [Fact]
    public void Wrong_phrase_or_tampering_opens_nothing()
    {
        var (book, _, _, a, _, _) = Sample();
        var text = LocalConnectionExport.Create(book, new Dictionary<Guid, string> { [a.Id] = "Segreta-1" }, Phrase, FastIterations);

        Assert.True(Assert.Throws<LocalExportException>(() => LocalConnectionExport.Open(text, "frase-sbagliata-lunga", [])).WrongPassphrase);
        Assert.True(Assert.Throws<LocalExportException>(() => LocalConnectionExport.Open(text, null, [])).WrongPassphrase);

        var node = JsonNode.Parse(text)!;
        var data = Convert.FromBase64String(node["data"]!.GetValue<string>());
        data[5] ^= 1;
        node["data"] = Convert.ToBase64String(data);
        Assert.True(Assert.Throws<LocalExportException>(() => LocalConnectionExport.Open(node.ToJsonString(), Phrase, [])).WrongPassphrase);

        // Cambiare i parametri della derivazione rende il file illeggibile, non più debole.
        var weaker = JsonNode.Parse(text)!;
        weaker["iterations"] = FastIterations + 1;
        Assert.True(Assert.Throws<LocalExportException>(() => LocalConnectionExport.Open(weaker.ToJsonString(), Phrase, [])).WrongPassphrase);
        weaker["iterations"] = 1000;
        Assert.False(Assert.Throws<LocalExportException>(() => LocalConnectionExport.Open(weaker.ToJsonString(), Phrase, [])).WrongPassphrase);
    }

    [Fact]
    public void Short_phrase_and_foreign_files_are_refused()
    {
        var (book, _, _, _, _, _) = Sample();

        Assert.Throws<LocalExportException>(() => LocalConnectionExport.Create(book, new Dictionary<Guid, string>(), "corta"));
        Assert.Throws<LocalExportException>(() => LocalConnectionExport.Open("{\"format\":\"altro\",\"version\":1}", null, []));
        Assert.Throws<LocalExportException>(() => LocalConnectionExport.Open("non json", null, []));
        Assert.Throws<LocalExportException>(() => LocalConnectionExport.Open(LocalConnectionFile.Serialize(book), null, []));
        var newer = JsonNode.Parse(LocalConnectionExport.Create(book))!;
        newer["version"] = LocalConnectionExport.Version + 1;
        Assert.Throws<LocalExportException>(() => LocalConnectionExport.Open(newer.ToJsonString(), null, []));
    }

    [Fact]
    public void Plain_files_with_passwords_inside_lose_them()
    {
        var node = JsonNode.Parse(LocalConnectionExport.Create(Sample().Book))!;
        node["connections"]![0]!["password"] = "in-chiaro";
        node["connections"]![1]!["password"] = "dpapi1:AAAA";

        var content = LocalConnectionExport.Open(node.ToJsonString(), null, []);

        Assert.All(content.Book.Connections, c => Assert.Null(c.Password));
    }

    [Fact]
    public void A_folder_exports_with_its_subtree_as_root()
    {
        var (book, folder, sub, a, b, outside) = Sample();

        var selected = LocalConnectionExport.Select(book, folder.Id);

        Assert.Equal(2, selected.Folders.Count);
        Assert.Null(selected.Folder(folder.Id)!.ParentId);
        Assert.Equal(folder.Id, selected.Folder(sub.Id)!.ParentId);
        Assert.Equal(new[] { a.Id, b.Id }.Order(), selected.Connections.Select(c => c.Id).Order());
        Assert.Null(selected.Connection(outside.Id));
        Assert.Throws<LocalExportException>(() => LocalConnectionExport.Select(book, Guid.NewGuid()));
    }

    [Fact]
    public void Import_adds_a_new_folder_with_new_ids_and_keeps_existing_items()
    {
        var (book, folder, _, a, _, _) = Sample();
        var text = LocalConnectionExport.Create(LocalConnectionExport.Select(book, folder.Id), new Dictionary<Guid, string> { [a.Id] = "Segreta-1" }, Phrase, FastIterations);
        var content = LocalConnectionExport.Open(text, Phrase, []);

        var result = LocalConnectionExport.Import(book, content, LocalConnectionExport.ContainerName(new DateTime(2026, 1, 2, 3, 4, 0)));

        Assert.Equal(2, result.Folders);
        Assert.Equal(2, result.Connections);
        Assert.Equal(book.Connections.Count + 2, result.Book.Connections.Count);
        Assert.Equal(book.Folders.Count + 3, result.Book.Folders.Count);
        Assert.Equal("Importate 2026-01-02 03.04", result.Book.Folder(result.ContainerId)!.Name);
        Assert.All(book.Connections, c => Assert.Equal(c, result.Book.Connection(c.Id)));

        var copy = result.Book.Connections.Single(c => c.Name == "switch-01" && c.Id != a.Id);
        Assert.Null(copy.Password);
        Assert.Equal("Segreta-1", Assert.Single(result.Passwords, p => p.Key == copy.Id).Value);
        Assert.Equal("Importate 2026-01-02 03.04 / Laboratorio / Rack A", result.Book.PathOf(copy.FolderId));

        var warnings = new List<string>();
        var normalized = LocalConnectionBook.Normalize(result.Book, ["dpapi1:"], warnings);
        Assert.Empty(warnings);
        Assert.Equal(result.Book.Connections.Count, normalized.Connections.Count);
    }

    [Fact]
    public void Import_keeps_the_depth_limit()
    {
        var book = LocalConnectionBook.Empty;
        Guid? parent = null;
        for (var i = 0; i < LocalConnectionBook.MaxDepth; i++)
        {
            var folder = new LocalFolder(Guid.NewGuid(), "Livello " + i, parent);
            book = book.SaveFolder(folder);
            parent = folder.Id;
        }

        book = book.Save(Ssh("in fondo", parent));
        var content = LocalConnectionExport.Open(LocalConnectionExport.Create(book), null, []);

        var result = LocalConnectionExport.Import(LocalConnectionBook.Empty, content, "Importate");
        var warnings = new List<string>();
        LocalConnectionBook.Normalize(result.Book, [], warnings);

        Assert.Empty(warnings);
        Assert.Equal(LocalConnectionBook.MaxDepth + 1, result.Book.Folders.Count);
        var deep = result.Book.Folders.Single(f => f.Name == "Livello 15");
        Assert.Equal(result.ContainerId, deep.ParentId);
        Assert.Equal(deep.Id, result.Book.Connections.Single().FolderId);
    }

    [Fact]
    public void Imported_items_are_added_to_the_current_tree()
    {
        var (book, _, _, _, _, _) = Sample();
        var content = LocalConnectionExport.Open(LocalConnectionExport.Create(book), null, []);
        var result = LocalConnectionExport.Import(LocalConnectionBook.Empty, content, "Importate");

        var merged = LocalConnectionExport.AddTo(book, result.Book);

        Assert.Equal(book.Connections.Count * 2, merged.Connections.Count);
        Assert.Equal(book.Folders.Count * 2 + 1, merged.Folders.Count);
        Assert.Throws<LocalExportException>(() => LocalConnectionExport.AddTo(merged, result.Book));
    }
}
