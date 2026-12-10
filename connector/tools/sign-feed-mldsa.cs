// Seconda firma del feed degli aggiornamenti, post-quantistica (ML-DSA-65, FIPS 204), accanto a
// quella ECDSA. PowerShell della pipeline non ha ML-DSA, quindi la firma la fa questo programma,
// eseguito con l'SDK .NET del progetto (dotnet run, senza file di progetto).
//
// Firma (pipeline): chiave privata PEM in MLDSA_KEY, chiave pubblica base64 in MLDSA_PUBLIC_KEY.
//   dotnet run tools/sign-feed-mldsa.cs -- firma releases/releases.win.json releases/releases.win.json.mldsa.sig
//
// Nuova coppia di chiavi (una volta, vedi docs/INSTALLAZIONE.md): la privata va nel file indicato,
// la pubblica (base64) viene scritta a video.
//   dotnet run tools/sign-feed-mldsa.cs -- nuova-chiave launcher-update-key-mldsa.pem
//
// Serve un sistema con ML-DSA: Windows 11 24H2/25H2 o Windows Server 2025 aggiornati, oppure Linux
// con OpenSSL 3.5 o successivo.
using System.Security.Cryptography;

if (!MLDsa.IsSupported)
{
    Console.Error.WriteLine("ML-DSA non disponibile su questo sistema (serve Windows 11 24H2/25H2 o Server 2025 aggiornati, o OpenSSL 3.5+).");
    return 2;
}

switch (args)
{
    case ["nuova-chiave", var keyFile]:
    {
        if (File.Exists(keyFile))
        {
            Console.Error.WriteLine($"{keyFile} esiste già: non lo sovrascrivo.");
            return 1;
        }

        using var key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
        File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem());
        Console.WriteLine($"Chiave privata in {keyFile} (segreto LAUNCHER_UPDATE_KEY_MLDSA). Chiave pubblica (variabile LAUNCHER_UPDATE_PUBLIC_KEY_MLDSA):");
        Console.WriteLine(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
        return 0;
    }

    case ["firma", var feedFile, var signatureFile]:
    {
        var pem = Environment.GetEnvironmentVariable("MLDSA_KEY");
        var expectedPublic = Environment.GetEnvironmentVariable("MLDSA_PUBLIC_KEY")?.Trim();
        if (string.IsNullOrWhiteSpace(pem))
        {
            Console.Error.WriteLine("Manca la chiave privata (MLDSA_KEY).");
            return 1;
        }

        using var key = MLDsa.ImportFromPem(pem);
        if (key.Algorithm != MLDsaAlgorithm.MLDsa65)
        {
            Console.Error.WriteLine($"Serve una chiave ML-DSA-65, non {key.Algorithm.Name}.");
            return 1;
        }

        // La chiave pubblica inserita nel Launcher deve essere quella di questa chiave privata:
        // altrimenti i Launcher rifiuterebbero il feed.
        var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        if (string.IsNullOrEmpty(expectedPublic) || publicKey != expectedPublic)
        {
            Console.Error.WriteLine("LAUNCHER_UPDATE_PUBLIC_KEY_MLDSA mancante o diversa dalla chiave di firma.");
            return 1;
        }

        var feed = File.ReadAllBytes(feedFile);
        var signature = key.SignData(feed);
        using (var check = MLDsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(expectedPublic)))
        {
            if (!check.VerifyData(feed, signature))
            {
                Console.Error.WriteLine("La firma appena creata non si verifica con la chiave pubblica.");
                return 1;
            }
        }

        File.WriteAllBytes(signatureFile, signature);
        Console.WriteLine($"Feed firmato con ML-DSA-65: {signatureFile}");
        return 0;
    }

    default:
        Console.Error.WriteLine("Uso: firma <feed> <file della firma> | nuova-chiave <file.pem>");
        return 1;
}
