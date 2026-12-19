using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Security;

namespace Launcher.Connector.Core.Ssh;

/// <summary>Agent SSH non raggiungibile o che rifiuta, con un messaggio per il tecnico.</summary>
public sealed class SshAgentException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Chiave pubblica offerta dall'agent.</summary>
public sealed record SshAgentKey(byte[] Blob, string Comment)
{
    public SshKeyInfo Info { get; } = SshKeys.Describe(Blob, Comment);
}

/// <summary>
/// Client del protocollo dell'agent SSH (draft-miller-ssh-agent): elenco delle chiavi e firme. La chiave
/// privata non esce mai dall'agent: il Launcher manda i dati da firmare e riceve la firma. Su Windows l'agent
/// è la named pipe di OpenSSH (\\.\pipe\openssh-ssh-agent), usata anche da 1Password, Bitwarden e KeePassXC.
/// Ogni richiesta apre un collegamento suo: l'agent può chiedere conferma al tecnico prima di firmare.
/// </summary>
public sealed class SshAgentClient(Func<Stream> connect)
{
    public const string DefaultPipe = "openssh-ssh-agent";

    private const byte Failure = 5;
    private const byte RequestIdentities = 11;
    private const byte IdentitiesAnswer = 12;
    private const byte SignRequest = 13;
    private const byte SignResponse = 14;
    private const int MaxMessage = 256 * 1024;
    private const int MaxKeys = 1000;

    /// <summary>Agent usato dalle connessioni (il Launcher lo imposta all'avvio con la pipe scelta).</summary>
    public static SshAgentClient Default { get; set; } = ForPipe(DefaultPipe);

    /// <summary>Agent su una named pipe locale (su Windows; altrove un socket Unix con quel nome).</summary>
    public static SshAgentClient ForPipe(string pipeName) => new(() =>
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        try
        {
            pipe.Connect(3000);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    });

    /// <summary>Chiavi dell'agent, nell'ordine in cui le offre.</summary>
    public IReadOnlyList<SshAgentKey> ListKeys()
    {
        var reply = Request(RequestIdentities, []);
        if (reply[0] != IdentitiesAnswer)
        {
            throw new SshAgentException("L'agent SSH non ha restituito le chiavi.");
        }

        var reader = new Reader(reply, 1);
        var count = reader.UInt32();
        if (count > MaxKeys)
        {
            throw new SshAgentException("Risposta dell'agent SSH non valida.");
        }

        var keys = new List<SshAgentKey>((int)count);
        for (var i = 0; i < count; i++)
        {
            var blob = reader.Bytes();
            var comment = Encoding.UTF8.GetString(reader.Bytes());
            keys.Add(new SshAgentKey(blob, comment));
        }

        return keys;
    }

    /// <summary>
    /// Firma dei dati con la chiave dell'agent; <paramref name="flags"/> sceglie l'algoritmo per le chiavi RSA
    /// (2 = rsa-sha2-256, 4 = rsa-sha2-512). Restituisce il blob della firma (nome dell'algoritmo e firma).
    /// </summary>
    public byte[] Sign(byte[] keyBlob, byte[] data, uint flags)
    {
        var payload = new MemoryStream();
        WriteBytes(payload, keyBlob);
        WriteBytes(payload, data);
        WriteUInt32(payload, flags);
        var reply = Request(SignRequest, payload.ToArray());
        if (reply[0] != SignResponse)
        {
            throw new SshAgentException("L'agent SSH non ha firmato: la richiesta è stata rifiutata o la chiave è bloccata.");
        }

        return new Reader(reply, 1).Bytes();
    }

    private byte[] Request(byte type, byte[] payload)
    {
        Stream stream;
        try
        {
            stream = connect();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
        {
            throw new SshAgentException(
                "Agent SSH non disponibile: avvia il servizio \"OpenSSH Authentication Agent\" di Windows o il gestore delle chiavi (1Password, Bitwarden…).", ex);
        }

        using (stream)
        {
            try
            {
                var message = new byte[5 + payload.Length];
                BinaryPrimitives.WriteUInt32BigEndian(message, (uint)(payload.Length + 1));
                message[4] = type;
                payload.CopyTo(message, 5);
                stream.Write(message);
                stream.Flush();

                var header = new byte[4];
                stream.ReadExactly(header);
                var length = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (length is 0 or > MaxMessage)
                {
                    throw new SshAgentException("Risposta dell'agent SSH non valida.");
                }

                var reply = new byte[length];
                stream.ReadExactly(reply);
                return reply[0] == Failure && type != Failure
                    ? throw new SshAgentException(type == SignRequest
                        ? "L'agent SSH non ha firmato: la richiesta è stata rifiutata o la chiave è bloccata."
                        : "L'agent SSH ha rifiutato la richiesta.")
                    : reply;
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException)
            {
                throw new SshAgentException("Collegamento con l'agent SSH interrotto: " + ex.Message, ex);
            }
        }
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteBytes(Stream stream, byte[] value)
    {
        WriteUInt32(stream, (uint)value.Length);
        stream.Write(value);
    }

    /// <summary>Lettura dei campi del protocollo (uint32 e stringhe con la lunghezza davanti).</summary>
    private sealed class Reader(byte[] data, int position)
    {
        public uint UInt32()
        {
            if (data.Length - position < 4)
            {
                throw new SshAgentException("Risposta dell'agent SSH non valida.");
            }

            var value = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
            position += 4;
            return value;
        }

        public byte[] Bytes()
        {
            var length = UInt32();
            if (length > data.Length - position)
            {
                throw new SshAgentException("Risposta dell'agent SSH non valida.");
            }

            var value = data.AsSpan(position, (int)length).ToArray();
            position += (int)length;
            return value;
        }
    }
}

/// <summary>Una chiave dell'agent per l'accesso di SSH.NET: le firme le fa l'agent.</summary>
public sealed class SshAgentKeySource : IPrivateKeySource
{
    public SshAgentKeySource(SshAgentClient agent, SshAgentKey key)
    {
        Key = key;
        var type = SshKeys.KeyType(key.Blob) ?? throw new SshAgentException("Chiave dell'agent SSH non valida.");

        // RSA: prima le firme SHA-2 (i server recenti non accettano più ssh-rsa con SHA-1).
        HostKeyAlgorithms = type == "ssh-rsa"
            ? [new AgentAlgorithm("rsa-sha2-512", agent, key, 4), new AgentAlgorithm("rsa-sha2-256", agent, key, 2), new AgentAlgorithm("ssh-rsa", agent, key, 0)]
            : [new AgentAlgorithm(type, agent, key, 0)];
    }

    public SshAgentKey Key { get; }

    public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; }

    /// <summary>Tipi di chiave che il Launcher sa usare con l'agent (non i certificati né le chiavi hardware sk-).</summary>
    public static bool Supports(SshAgentKey key) => SshKeys.KeyType(key.Blob) is { } type
        && (type is "ssh-ed25519" or "ssh-rsa" || type.StartsWith("ecdsa-sha2-nistp", StringComparison.Ordinal)) && !type.Contains("-cert-", StringComparison.Ordinal);

    private sealed class AgentAlgorithm(string name, SshAgentClient agent, SshAgentKey key, uint flags) : HostAlgorithm(name)
    {
        public override byte[] Data => key.Blob;

        public override byte[] Sign(byte[] data) => agent.Sign(key.Blob, data, flags);

        // Serve solo per verificare la chiave del server, non per l'accesso.
        public override bool VerifySignature(byte[] data, byte[] signature) => throw new NotSupportedException();
    }
}
