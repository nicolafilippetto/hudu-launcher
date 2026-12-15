using System.Windows;
using Launcher.Connector.Core;

namespace Launcher.Connector.Sessions;

/// <summary>Una credenziale personale della cassaforte di questo PC, da provare al posto di quella rifiutata.</summary>
public sealed record PersonalChoice(int Id, string Name, string? Username)
{
    public string Label => string.IsNullOrEmpty(Username) ? Name : $"{Name} ({Username})";
}

/// <summary>
/// Cosa può offrire la scheda RDP quando il server rifiuta le credenziali, oltre all'inserimento a mano.
/// Le password restano nella cassaforte: si leggono solo quando il tecnico sceglie.
/// </summary>
/// <param name="ListPersonal">Credenziali personali salvate su questo PC con una password.</param>
/// <param name="LoadPersonal">Utente e password di una credenziale personale (null se non c'è più).</param>
/// <param name="UpdatePersonal">Chiede la password corretta, la salva e la restituisce (null se annullato).</param>
public sealed record RdpCredentialHelp(
    Func<CancellationToken, Task<IReadOnlyList<PersonalChoice>>> ListPersonal,
    Func<int, CancellationToken, Task<CredentialInfo?>> LoadPersonal,
    Func<PersonalCredentialRef, Window, CancellationToken, Task<CredentialInfo?>> UpdatePersonal);
