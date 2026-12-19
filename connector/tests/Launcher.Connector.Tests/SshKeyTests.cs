using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Files;
using Launcher.Connector.Core.Local;
using Launcher.Connector.Core.Ssh;

namespace Launcher.Connector.Tests;

/// <summary>Chiavi SSH: lettura, salvataggio nelle connessioni, esportazione e protocollo dell'agent.</summary>
/// <remarks>Le chiavi si generano a ogni esecuzione: nel repository non c'è nessuna chiave privata.</remarks>
public sealed class SshKeyTests
{
    private const string Phrase = "frase-di-prova-lunga";

    private static string EcKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportECPrivateKeyPem();

    private static string RsaKey() => RSA.Create(2048).ExportRSAPrivateKeyPem();

    private static LocalConnection KeyConnection(SshKeySource source, string? stored = null) =>
        new(Guid.NewGuid(), "server-01", ConnectionProtocol.Ssh, "192.0.2.10", null, null, "admin", null,
            KeySource: source, PrivateKey: stored, KeyFingerprint: source == SshKeySource.Agent ? "SHA256:abc" : null, KeyLabel: "ECDSA SHA256:abc");

    [Fact]
    public void Keys_are_recognized_with_type_and_fingerprint()
    {
        var ec = SshKeys.Inspect(new SshKeyMaterial(EcKey(), null));
        Assert.Equal("ECDSA", ec.Type);
        Assert.StartsWith("SHA256:", ec.Fingerprint, StringComparison.Ordinal);
        Assert.DoesNotContain("=", ec.Fingerprint, StringComparison.Ordinal);

        var rsa = SshKeys.Inspect(new SshKeyMaterial(RsaKey().Replace("\n", "\r\n", StringComparison.Ordinal), null));
        Assert.Equal("RSA 2048", rsa.Type);

        // La stessa chiave dà sempre la stessa impronta.
        var text = EcKey();
        Assert.Equal(SshKeys.Inspect(new SshKeyMaterial(text, null)).Fingerprint, SshKeys.Inspect(new SshKeyMaterial(text, null)).Fingerprint);
    }

    [Fact]
    public void Encrypted_keys_need_the_right_passphrase()
    {
        // RSA: la struttura PKCS#8 è la stessa su Windows e Linux (per ECDSA .NET la scrive diversa a seconda del sistema).
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportEncryptedPkcs8PrivateKeyPem("passphrase-giusta",
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10_000));

        Assert.Contains("protetta", Assert.Throws<SshKeyException>(() => SshKeys.Inspect(new SshKeyMaterial(pem, null))).Message, StringComparison.Ordinal);
        Assert.Throws<SshKeyException>(() => SshKeys.Inspect(new SshKeyMaterial(pem, "sbagliata")));
        Assert.Equal("RSA 2048", SshKeys.Inspect(new SshKeyMaterial(pem, "passphrase-giusta")).Type);
    }

    [Fact]
    public void Public_keys_and_garbage_are_rejected_with_a_message()
    {
        Assert.Contains("pubblica", Assert.Throws<SshKeyException>(() => SshKeys.Inspect(new SshKeyMaterial("ssh-ed25519 AAAAC3Nza commento", null))).Message, StringComparison.Ordinal);
        Assert.Throws<SshKeyException>(() => SshKeys.Inspect(new SshKeyMaterial("non è una chiave", null)));
        Assert.Throws<SshKeyException>(() => SshKeys.Inspect(new SshKeyMaterial(new string('A', SshKeys.MaxKeyText + 1), null)));
        Assert.Throws<SshKeyException>(() => SshKeys.Inspect(new SshKeyMaterial(EcKey(), new string('x', SshKeys.MaxPassphrase + 1))));
    }

    [Fact]
    public void Key_files_are_read_with_a_size_limit()
    {
        var dir = Directory.CreateTempSubdirectory("hl-keys-");
        try
        {
            var good = Path.Combine(dir.FullName, "id_ecdsa");
            File.WriteAllText(good, EcKey());
            var sources = SshKeys.Sources(new SshKeyCredential(SshKeySource.File, FilePath: good));
            Assert.Single(sources);

            var big = Path.Combine(dir.FullName, "grande.key");
            File.WriteAllBytes(big, new byte[SshKeys.MaxKeyText + 1]);
            Assert.Throws<SshKeyException>(() => SshKeys.ReadFile(big));
            Assert.Throws<SshKeyException>(() => SshKeys.ReadFile(Path.Combine(dir.FullName, "manca")));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Material_serializes_without_showing_secrets()
    {
        var material = new SshKeyMaterial("CHIAVE", "segreta");
        var round = SshKeyMaterial.Parse(material.Serialize());
        Assert.Equal(material, round);
        Assert.Null(SshKeyMaterial.Parse(new SshKeyMaterial("CHIAVE", "").Serialize())!.Passphrase);
        Assert.Null(SshKeyMaterial.Parse("non json"));
        Assert.Null(SshKeyMaterial.Parse("{\"key\":\"\"}"));
        Assert.DoesNotContain("CHIAVE", material.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("segreta", new SshKeyCredential(SshKeySource.File, FilePath: "C:\\k", FilePassphrase: "segreta").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("segreta", new PortalSshKey("id_rsa", "segreta").ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Portal_keys_use_the_credential_password_as_passphrase()
    {
        using var rsa = RSA.Create(2048);
        var encrypted = rsa.ExportEncryptedPkcs8PrivateKeyPem("Password-Hudu-1",
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10_000));
        Assert.True(SshKeys.LooksEncrypted(encrypted));
        Assert.Equal("Password-Hudu-1", SshKeys.FromPortal(encrypted, "Password-Hudu-1")!.Value.Material.Passphrase);
        Assert.Null(SshKeys.FromPortal(encrypted, "altra"));
        Assert.Null(SshKeys.FromPortal(encrypted, null));

        // Chiave in chiaro: la password non diventa la passphrase.
        var plain = SshKeys.FromPortal(EcKey(), "Password-Hudu-1");
        Assert.Null(plain!.Value.Material.Passphrase);
        Assert.Equal("ECDSA", plain.Value.Info.Type);
        Assert.Null(SshKeys.FromPortal("non è una chiave", "x"));
    }

    [Fact]
    public void Portal_credential_reads_ssh_keys_from_json()
    {
        var json = """{"username":"admin","password":"pw","sshKeys":[{"name":"id_ed25519","privateKey":"CHIAVE"}]}""";
        var credential = System.Text.Json.JsonSerializer.Deserialize<CredentialInfo>(json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.Equal("id_ed25519", Assert.Single(credential.SshKeys!).Name);
        Assert.Equal("CHIAVE", credential.SshKeys![0].PrivateKey);
        Assert.Null(credential.SshKey);
        Assert.DoesNotContain("CHIAVE", credential.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Key_secret_id_is_stable_and_different_from_the_connection()
    {
        var id = Guid.NewGuid();
        Assert.Equal(LocalConnection.KeySecretId(id), LocalConnection.KeySecretId(id));
        Assert.NotEqual(id, LocalConnection.KeySecretId(id));
        Assert.NotEqual(LocalConnection.KeySecretId(id), LocalConnection.KeySecretId(Guid.NewGuid()));
    }

    [Fact]
    public void Saved_connections_accept_stored_and_agent_keys_only_for_ssh_protocols()
    {
        Assert.Null(KeyConnection(SshKeySource.Stored, "dpapi1:AAAA").Validate());
        Assert.Null(KeyConnection(SshKeySource.Agent).Validate());
        Assert.NotNull(KeyConnection(SshKeySource.File).Validate());
        Assert.NotNull(KeyConnection((SshKeySource)42).Validate());
        Assert.NotNull((KeyConnection(SshKeySource.Agent) with { Protocol = ConnectionProtocol.Telnet }).Validate());
        Assert.Null((KeyConnection(SshKeySource.Agent) with { Protocol = ConnectionProtocol.Sftp }).Validate());
        Assert.NotNull((KeyConnection(SshKeySource.Agent) with { KeyLabel = "a\nb" }).Validate());
    }

    [Fact]
    public void Connection_info_carries_the_key_choice()
    {
        var material = new SshKeyMaterial("CHIAVE", null);
        var stored = KeyConnection(SshKeySource.Stored, "dpapi1:AAAA").ToConnectionInfo(null, "Locale", material);
        Assert.Equal(SshKeySource.Stored, stored.Credential!.SshKey!.Source);
        Assert.Same(material, stored.Credential.SshKey.Material);
        Assert.Equal("admin", stored.Credential.Username);
        Assert.Null(stored.Credential.Password);

        var agent = KeyConnection(SshKeySource.Agent).ToConnectionInfo("pw", "Locale");
        Assert.Equal("SHA256:abc", agent.Credential!.SshKey!.AgentFingerprint);
        Assert.Null(agent.Credential.SshKey.Material);
        Assert.Equal("pw", agent.Credential.Password);

        var plain = (KeyConnection(SshKeySource.Agent) with { KeySource = null }).ToConnectionInfo("pw", "Locale");
        Assert.Null(plain.Credential!.SshKey);
    }

    [Fact]
    public void File_version_rises_only_with_keys_and_plain_keys_are_dropped()
    {
        var plain = LocalConnectionBook.Empty.Save(KeyConnection(SshKeySource.Agent) with { KeySource = null });
        Assert.Contains("\"version\": 1", LocalConnectionFile.Serialize(plain), StringComparison.Ordinal);

        var withKey = LocalConnectionBook.Empty.Save(KeyConnection(SshKeySource.Stored, "dpapi1:AAAA")).Save(KeyConnection(SshKeySource.Stored, "-----BEGIN"));
        var text = LocalConnectionFile.Serialize(withKey);
        Assert.Contains("\"version\": 2", text, StringComparison.Ordinal);

        var loaded = LocalConnectionFile.Parse(text, "dpapi1:");
        Assert.False(loaded.ReadOnly);
        Assert.Equal(1, loaded.Book.Connections.Count(c => c.HasPrivateKey));
        Assert.Contains(loaded.Warnings, w => w.Contains("chiave SSH non cifrata", StringComparison.Ordinal));
        Assert.All(loaded.Book.Connections, c => Assert.Equal(SshKeySource.Stored, c.KeySource));
    }

    [Fact]
    public void Export_carries_keys_only_when_encrypted()
    {
        var stored = KeyConnection(SshKeySource.Stored, "dpapi1:AAAA");
        var agent = KeyConnection(SshKeySource.Agent);
        var book = LocalConnectionBook.Empty.Save(stored).Save(agent);
        var key = new SshKeyMaterial(EcKey(), "pp").Serialize();
        var keys = new Dictionary<Guid, string> { [stored.Id] = key, [agent.Id] = key };

        var open = LocalConnectionExport.Create(book, keys: keys);
        Assert.DoesNotContain("BEGIN", open, StringComparison.Ordinal);
        Assert.DoesNotContain("dpapi1", open, StringComparison.Ordinal);

        var text = LocalConnectionExport.Create(book, new Dictionary<Guid, string>(), Phrase, LocalConnectionExport.MinIterations, keys);
        Assert.DoesNotContain("BEGIN", text, StringComparison.Ordinal);
        var content = LocalConnectionExport.Open(text, Phrase, []);

        // Solo la connessione con la chiave importata porta la chiave; quella dell'agent no.
        Assert.Equal(key, Assert.Single(content.Keys, k => k.Key == stored.Id).Value);
        Assert.DoesNotContain(agent.Id, content.Keys.Keys);
        Assert.All(content.Book.Connections, c => Assert.Null(c.PrivateKey));

        var result = LocalConnectionExport.Import(LocalConnectionBook.Empty, content, "Importate");
        var imported = Assert.Single(result.Book.Connections, c => c.KeySource == SshKeySource.Stored);
        Assert.Equal(key, result.Keys[imported.Id]);
        Assert.Single(result.Keys);
        Assert.Equal(SshKeySource.Agent, Assert.Single(result.Book.Connections, c => c.KeySource == SshKeySource.Agent).KeySource);
    }

    [Fact]
    public void Login_tries_the_key_first_and_the_password_only_if_there_is_one()
    {
        var credential = new SshKeyCredential(SshKeySource.Stored, new SshKeyMaterial(EcKey(), null));
        var keyOnly = SshLogin.Create(new SshTarget("192.0.2.10", 22, "admin", "", _ => true, credential));
        Assert.Equal(["publickey"], keyOnly.AuthenticationMethods.Select(m => m.Name));

        var both = SshLogin.Create(new SshTarget("192.0.2.10", 22, "admin", "pw", _ => true, credential));
        Assert.Equal(["publickey", "password", "keyboard-interactive"], both.AuthenticationMethods.Select(m => m.Name));

        var password = SshLogin.Create(new SshTarget("192.0.2.10", 22, "admin", "pw", _ => true));
        Assert.Equal(["password", "keyboard-interactive"], password.AuthenticationMethods.Select(m => m.Name));

        Assert.Throws<SshKeyException>(() => SshLogin.Create(new SshTarget("192.0.2.10", 22, "admin", "", _ => true, new SshKeyCredential(SshKeySource.Stored))));
        Assert.DoesNotContain("pw", new SshTarget("h", 22, "u", "pw", _ => true).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Agent_lists_keys_and_signs_with_sha2_for_rsa()
    {
        var ed = Blob("ssh-ed25519", [1, 2, 3]);
        var rsa = Blob("ssh-rsa", [4, 5, 6]);
        var cert = Blob("ssh-ed25519-cert-v01@openssh.com", [7]);
        var agent = new FakeAgent([(ed, "portatile"), (rsa, "server"), (cert, "certificato")]);
        var client = new SshAgentClient(agent.Connect);

        var keys = client.ListKeys();
        Assert.Equal(["portatile", "server", "certificato"], keys.Select(k => k.Comment));
        Assert.Equal("ED25519", keys[0].Info.Type);
        Assert.Equal(SshKeys.Fingerprint(ed), keys[0].Info.Fingerprint);
        Assert.False(SshAgentKeySource.Supports(keys[2]));

        var source = new SshAgentKeySource(client, keys[1]);
        Assert.Equal(["rsa-sha2-512", "rsa-sha2-256", "ssh-rsa"], source.HostKeyAlgorithms.Select(a => a.Name));
        var signature = source.HostKeyAlgorithms.First().Sign([9, 9]);
        Assert.Equal(4u, agent.LastFlags);
        Assert.Equal(rsa, agent.LastKey);
        Assert.Equal(Encoding.ASCII.GetBytes("firma"), signature);

        Assert.Equal(["ssh-ed25519"], new SshAgentKeySource(client, keys[0]).HostKeyAlgorithms.Select(a => a.Name));
    }

    [Fact]
    public void Agent_refusals_and_bad_answers_become_messages()
    {
        var refusing = new SshAgentClient(new FakeAgent([(Blob("ssh-ed25519", [1]), "k")]) { RefuseSign = true }.Connect);
        Assert.Contains("non ha firmato", Assert.Throws<SshAgentException>(() => refusing.Sign([1], [2], 0)).Message, StringComparison.Ordinal);

        var missing = new SshAgentClient(() => throw new IOException("pipe assente"));
        Assert.Contains("non disponibile", Assert.Throws<SshAgentException>(() => missing.ListKeys()).Message, StringComparison.Ordinal);

        // Lunghezza dichiarata enorme: niente allocazioni, errore.
        var huge = new SshAgentClient(() => new ReplyStream([0x7F, 0xFF, 0xFF, 0xFF, 12]));
        Assert.Throws<SshAgentException>(() => huge.ListKeys());

        // Troppe chiavi dichiarate.
        var many = new SshAgentClient(() => new ReplyStream(Frame([12, 0, 0, 0x27, 0x11])));
        Assert.Throws<SshAgentException>(() => many.ListKeys());

        // Risposta interrotta a metà.
        var cut = new SshAgentClient(() => new ReplyStream([0, 0, 0, 10, 12, 0]));
        Assert.Throws<SshAgentException>(() => cut.ListKeys());
    }

    [Fact]
    public void Agent_with_wanted_fingerprint_uses_only_that_key()
    {
        var a = Blob("ssh-ed25519", [1]);
        var b = Blob("ssh-ed25519", [2]);
        var previous = SshAgentClient.Default;
        try
        {
            SshAgentClient.Default = new SshAgentClient(new FakeAgent([(a, "a"), (b, "b")]).Connect);
            Assert.Equal(2, SshKeys.Sources(new SshKeyCredential(SshKeySource.Agent)).Count);
            var only = Assert.Single(SshKeys.Sources(new SshKeyCredential(SshKeySource.Agent, AgentFingerprint: SshKeys.Fingerprint(b))));
            Assert.Equal(b, ((SshAgentKeySource)only).Key.Blob);
            Assert.Throws<SshAgentException>(() => SshKeys.Sources(new SshKeyCredential(SshKeySource.Agent, AgentFingerprint: "SHA256:altra")));

            SshAgentClient.Default = new SshAgentClient(new FakeAgent([]).Connect);
            Assert.Contains("non ha chiavi", Assert.Throws<SshAgentException>(() => SshKeys.Sources(new SshKeyCredential(SshKeySource.Agent))).Message, StringComparison.Ordinal);
        }
        finally
        {
            SshAgentClient.Default = previous;
        }
    }

    private static byte[] Blob(string type, byte[] rest)
    {
        var stream = new MemoryStream();
        WriteString(stream, Encoding.ASCII.GetBytes(type));
        WriteString(stream, rest);
        return stream.ToArray();
    }

    private static void WriteString(Stream stream, byte[] value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)value.Length);
        stream.Write(length);
        stream.Write(value);
    }

    private static byte[] Frame(byte[] body)
    {
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    /// <summary>Agent finto: risponde a elenco e firma come l'agent di OpenSSH.</summary>
    private sealed class FakeAgent(IReadOnlyList<(byte[] Blob, string Comment)> keys)
    {
        public bool RefuseSign { get; init; }

        public uint LastFlags { get; private set; }

        public byte[]? LastKey { get; private set; }

        public Stream Connect() => new AgentStream(this);

        private byte[] Answer(byte[] request)
        {
            var body = new MemoryStream();
            switch (request[0])
            {
                case 11:
                    body.WriteByte(12);
                    var count = new byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(count, (uint)keys.Count);
                    body.Write(count);
                    foreach (var (blob, comment) in keys)
                    {
                        WriteString(body, blob);
                        WriteString(body, Encoding.UTF8.GetBytes(comment));
                    }

                    break;
                case 13 when !RefuseSign:
                    var position = 1;
                    LastKey = Read(request, ref position);
                    _ = Read(request, ref position);
                    LastFlags = BinaryPrimitives.ReadUInt32BigEndian(request.AsSpan(position));
                    body.WriteByte(14);
                    WriteString(body, Encoding.ASCII.GetBytes("firma"));
                    break;
                default:
                    body.WriteByte(5);
                    break;
            }

            return Frame(body.ToArray());
        }

        private static byte[] Read(byte[] data, ref int position)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
            var value = data.AsSpan(position + 4, length).ToArray();
            position += 4 + length;
            return value;
        }

        private sealed class AgentStream(FakeAgent agent) : Stream
        {
            private readonly MemoryStream _request = new();
            private MemoryStream? _reply;

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => throw new NotSupportedException();

            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_reply is null)
                {
                    var frame = _request.ToArray();
                    _reply = new MemoryStream(agent.Answer(frame[4..]));
                }

                return _reply.Read(buffer, offset, count);
            }

            public override void Write(byte[] buffer, int offset, int count) => _request.Write(buffer, offset, count);

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }

    /// <summary>Flusso che ignora la richiesta e restituisce una risposta fissa.</summary>
    private sealed class ReplyStream(byte[] reply) : MemoryStream(reply)
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
        }
    }
}
