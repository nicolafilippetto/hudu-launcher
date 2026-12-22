namespace Launcher.Connector.Core;

/// <summary>
/// Dimensione del terminale da comunicare al server (SSH "window-change"). La finestra può cambiare
/// mentre il collegamento si sta ancora aprendo (scheda che compare, font caricato, finestra ingrandita):
/// quei cambi non vanno persi, altrimenti il server crede che le righe abbiano un'altra larghezza e
/// bash, ridisegnando una riga lunga (frecce, Canc), scrive nel punto sbagliato.
/// </summary>
public sealed class TerminalWindowSize(int columns, int rows)
{
    private readonly Lock _gate = new();
    private (int Columns, int Rows) _latest = Clamp(columns, rows);
    private (int Columns, int Rows)? _sent;

    /// <summary>Ultima dimensione chiesta: quella con cui aprire il terminale sul server.</summary>
    public (int Columns, int Rows) Current
    {
        get
        {
            lock (_gate)
            {
                return _latest;
            }
        }
    }

    /// <summary>
    /// Nuova dimensione della finestra. Restituisce quella da inviare subito al server, oppure null se il
    /// terminale sul server non è ancora aperto (la si userà all'apertura) o se non cambia nulla.
    /// </summary>
    public (int Columns, int Rows)? Request(int columns, int rows)
    {
        lock (_gate)
        {
            _latest = Clamp(columns, rows);
            if (_sent is null || _sent == _latest)
            {
                return null;
            }

            _sent = _latest;
            return _latest;
        }
    }

    /// <summary>
    /// Il terminale sul server è stato aperto con <paramref name="opened"/>. Se nel frattempo la finestra
    /// è cambiata, restituisce la dimensione da inviare subito.
    /// </summary>
    public (int Columns, int Rows)? Opened((int Columns, int Rows) opened)
    {
        lock (_gate)
        {
            _sent = opened;
            if (_latest == opened)
            {
                return null;
            }

            _sent = _latest;
            return _latest;
        }
    }

    private static (int Columns, int Rows) Clamp(int columns, int rows) => (Math.Clamp(columns, 2, 1000), Math.Clamp(rows, 1, 1000));
}
