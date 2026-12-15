using System.Security.Cryptography;
using System.Text;
using Launcher.Connector.Core;

namespace Launcher.Connector.Tests;

/// <summary>Cassaforte delle credenziali personali: AES-256-GCM con la chiave del portale, legata all'utente.</summary>
public sealed class PersonalVaultTests
{
    private const string Ticket = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abcd";

    private static VaultContent Sample() => VaultContent.Empty
        .With(new PersonalSecret(7, "Cliente - Domain Admin", "DOM\\mario", "S3greta!", "JBSWY3DPEHPK3PXP", DateTimeOffset.UnixEpoch))
        .With(new PersonalSecret(9, "Firewall", "admin", "altra", null, DateTimeOffset.UnixEpoch)) with
    {
        Backup = new VaultBackup(new Dictionary<string, string> { ["CompactToolbar"] = "1" }, "{}", DateTimeOffset.UnixEpoch),
    };

    [Fact]
    public void Round_trip_keeps_everything_and_the_file_reveals_nothing()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var file = PersonalVaultFile.Encrypt(Sample(), "vault-1", key);
        var text = Encoding.UTF8.GetString(file);
        Assert.DoesNotContain("S3greta", text, StringComparison.Ordinal);
        Assert.DoesNotContain("mario", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Domain Admin", text, StringComparison.Ordinal);

        var content = PersonalVaultFile.Decrypt(file, "vault-1", key);
        Assert.Equal("S3greta!", content.Find(7)!.Password);
        Assert.Equal("DOM\\mario", content.Find(7)!.Username);
        Assert.True(content.Find(7)!.HasOtp);
        Assert.False(content.Find(9)!.HasOtp);
        Assert.Equal("1", content.Backup!.Settings["CompactToolbar"]);
    }

    [Fact]
    public void Wrong_key_other_user_or_tampering_are_refused()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var file = PersonalVaultFile.Encrypt(Sample(), "vault-1", key);
        Assert.Throws<VaultException>(() => PersonalVaultFile.Decrypt(file, "vault-1", RandomNumberGenerator.GetBytes(32)));
        Assert.Throws<VaultException>(() => PersonalVaultFile.Decrypt(file, "vault-2", key));

        // Cambiare l'identificativo nel file non basta: è nei dati autenticati.
        var forged = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(file).Replace("\"vault-1\"", "\"vault-2\"", StringComparison.Ordinal));
        Assert.Throws<VaultException>(() => PersonalVaultFile.Decrypt(forged, "vault-2", key));

        var flipped = (byte[])file.Clone();
        var data = Encoding.UTF8.GetString(flipped).IndexOf("\"data\":\"", StringComparison.Ordinal) + 9;
        flipped[data] = (byte)(flipped[data] == 'A' ? 'B' : 'A');
        Assert.Throws<VaultException>(() => PersonalVaultFile.Decrypt(flipped, "vault-1", key));
        Assert.Throws<VaultException>(() => PersonalVaultFile.Decrypt("non json"u8.ToArray(), "vault-1", key));
    }

    [Fact]
    public void Save_is_atomic_and_unreadable_files_are_set_aside_not_deleted()
    {
        var folder = Path.Combine(Path.GetTempPath(), "vault-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = PersonalVaultFile.DefaultPath(folder);
            var key = RandomNumberGenerator.GetBytes(32);
            Assert.Empty(PersonalVaultFile.Load(path, "v", key).Credentials);
            PersonalVaultFile.Save(path, Sample(), "v", key);
            Assert.False(File.Exists(path + ".tmp"));
            Assert.Equal(2, PersonalVaultFile.Load(path, "v", key).Credentials.Count);

            var aside = PersonalVaultFile.SetAside(path, new DateTimeOffset(2026, 12, 15, 8, 30, 0, TimeSpan.Zero));
            Assert.False(File.Exists(path));
            Assert.True(File.Exists(aside));
            Assert.Contains("non-leggibile-20261215-083000", aside, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void Sync_results_remove_and_rename_entries()
    {
        var content = Sample().Without([9]).Renamed([new PersonalSyncName(7, "Nuovo nome"), new PersonalSyncName(9, "ignorato")]);
        Assert.Equal(["Nuovo nome"], content.Credentials.Select(c => c.Name));
        Assert.Equal("altra", Sample().With(Sample().Find(9)!).Find(9)!.Password);
    }

    [Fact]
    public void Otp_is_computed_locally_from_the_secret()
    {
        // Vettore di RFC 6238 (SHA1, segreto "12345678901234567890"), 8 cifre, al secondo 59.
        var secret = "otpauth://totp/x?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&digits=8";
        Assert.Equal("94287082", Totp.Compute(secret, DateTimeOffset.FromUnixTimeSeconds(59))!.Value.Code);
        Assert.True(Totp.IsValid("JBSW Y3DP EHPK 3PXP"));
        Assert.False(Totp.IsValid("non è base32!"));
        var credential = Sample().Find(7)!.ToCredential(DateTimeOffset.FromUnixTimeSeconds(59));
        Assert.Equal(6, credential.Otp!.Length);
        Assert.Null(Sample().Find(9)!.ToCredential(DateTimeOffset.UnixEpoch).Otp);
    }

    [Theory]
    [InlineData("hudulauncher://credential?ticket=" + Ticket + "&portal=https%3A%2F%2Flauncher.example.com", LaunchAction.Credential)]
    [InlineData("hudulauncher://sync?portal=https%3A%2F%2Flauncher.example.com", LaunchAction.Sync)]
    [InlineData("hudulauncher://sync", LaunchAction.Sync)]
    [InlineData("hudulauncher://offline?ticket=" + Ticket, LaunchAction.Offline)]
    public void Personal_links_are_recognised_and_round_trip(string link, LaunchAction action)
    {
        var request = LaunchRequest.Parse(link);
        Assert.NotNull(request);
        Assert.Equal(action, request.Action);
        Assert.Equal(request, LaunchRequest.Parse(request.ToLink()));
    }

    [Theory]
    // Salvare una credenziale richiede il biglietto e Microsoft 365; la sincronizzazione non accetta biglietti.
    [InlineData("hudulauncher://credential?portal=https%3A%2F%2Flauncher.example.com")]
    [InlineData("hudulauncher://credential?ticket=" + Ticket + "&auth=local")]
    [InlineData("hudulauncher://sync?ticket=" + Ticket)]
    [InlineData("hudulauncher://sync?auth=local")]
    [InlineData("hudulauncher://sync?portal=http%3A%2F%2Fevil.example.com")]
    [InlineData("hudulauncher://1?ticket=" + Ticket)]
    public void Malformed_personal_links_are_refused(string link) => Assert.Null(LaunchRequest.Parse(link));

    [Fact]
    public void Negative_web_login_ids_are_personal()
    {
        Assert.Equal(7, new WebLoginCandidate(-7, "x", null).PersonalId);
        Assert.Null(new WebLoginCandidate(7, "x", null).PersonalId);
    }
}
