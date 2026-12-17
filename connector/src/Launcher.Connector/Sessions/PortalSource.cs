using System.Diagnostics;
using Launcher.Connector.Core;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Preferiti e recenti del portale per il pannello delle connessioni: solo nomi, in memoria (mai nel file).
/// Un clic apre il portale nel browser su quell'asset e il tecnico si collega da lì come sempre: il Launcher
/// non riceve indirizzi né credenziali per questa via, quindi i permessi restano quelli del portale.
/// </summary>
public sealed class PortalSource(ConnectionWorkflow workflow, Func<IntPtr> window)
{
    public static bool Configured => ConnectionWorkflow.ConfiguredPortal is not null;

    /// <summary>Elenco aggiornato; null se serve l'accesso 365 e <paramref name="interactive"/> è false.</summary>
    public Task<(Uri Portal, PortalConnections Items)?> LoadAsync(bool interactive, CancellationToken ct) =>
        workflow.PortalConnectionsAsync(window(), interactive, ct);

    public static void Open(Uri portal, PortalAssetItem item) =>
        Process.Start(new ProcessStartInfo(PortalClient.AssetLink(portal, item.CompanyId, item.Name).ToString()) { UseShellExecute = true })?.Dispose();
}
