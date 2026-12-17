namespace Launcher.Connector.Sessions;

/// <summary>Finestra delle schede, per le schede collegate (sessioni tmux o screen) aperte da una sessione.</summary>
public interface ITabHost
{
    /// <summary>
    /// Apre accanto a <paramref name="origin"/> la scheda della sessione <paramref name="key"/>; se è già
    /// aperta la mostra. <paramref name="create"/> crea la sessione solo se serve.
    /// </summary>
    void OpenLinked(ISessionView origin, string key, string name, Func<ISessionView> create);

    /// <summary>Chiude la scheda della sessione <paramref name="key"/>, se è aperta (sessione terminata).</summary>
    void CloseLinked(ISessionView origin, string key);
}
