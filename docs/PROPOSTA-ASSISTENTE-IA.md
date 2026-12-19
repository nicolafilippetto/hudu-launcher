# Hudu Launcher — Assistente IA tramite MCP (proposta)

Stato: proposta, dicembre 2026 — **non implementata**.

## 1. Obiettivo

Durante una sessione il tecnico può chiedere aiuto a un assistente IA (per esempio Claude Desktop)
che vede **solo ciò che il tecnico condivide** e **non esegue nulla senza conferma**:

- in **SSH, Telnet e seriale** legge l'output del terminale, spiega errori e configurazioni
  (per esempio le policy di un firewall) e propone comandi;
- nelle **pagine web** legge il testo della pagina aperta (pannelli di gestione, report);
- in **RDP** analizza l'immagine della sessione o i dati raccolti da uno script in sola lettura
  (Event Viewer, servizi, aggiornamenti, dischi).

Non sono obiettivi: un assistente che lavora da solo, la gestione di mouse e tastiera, agenti
installati sui server dei clienti, l'accesso dell'IA alle credenziali.

## 2. Come funziona

Il Launcher espone un **server MCP locale** (Model Context Protocol, lo standard aperto con cui i
client IA usano strumenti esterni). Il client IA lo avvia sul PC del tecnico e ci parla tramite
stdin/stdout: **nessuna porta aperta, nessun URL pubblico, nessun servizio in cloud da esporre**.

```
 PC del tecnico
 ┌──────────────────────────────────────────────────────────────────┐
 │ Client IA (Claude Desktop, Claude Code, altri client MCP)        │
 │      │ stdio (processo figlio)                                   │
 │      ▼                                                           │
 │ Ponte MCP ──── named pipe (solo l'utente corrente) ────┐         │
 │                                                        ▼         │
 │                                  Hudu Launcher (istanza aperta)  │
 │                                  - schede condivise              │
 │                                  - conferma dei comandi          │
 │                                  - registro delle attività       │
 └──────────────────────────────────────────────────────────────────┘
          │ HTTPS                                  │ RDP / SSH / web
          ▼                                        ▼
  servizio del modello IA                   server dei clienti
  (riceve solo ciò che è condiviso)
```

Il modello **non gira in locale**: il testo o l'immagine che il Launcher restituisce a uno strumento
arriva al fornitore del modello. Per questo le regole del capitolo 5 decidono cosa può uscire.

### 2.1 Ponte MCP

- Un piccolo eseguibile console (`Launcher.Mcp.exe`) nello stesso pacchetto e firmato come il
  Launcher. In alternativa lo stesso `Launcher.Connector.exe` avviato con `--mcp`: è da decidere in
  fase 0, perché è un eseguibile con interfaccia grafica e va verificato che usi bene stdin/stdout
  rediretti.
- Implementato con l'SDK MCP ufficiale per .NET, con i soli strumenti del capitolo 3.
- Non contiene logica: inoltra le richieste al Launcher aperto. Se il Launcher non è aperto, ogni
  strumento risponde "Hudu Launcher non è aperto".

### 2.2 Canale con il Launcher

- Named pipe con nome legato al SID dell'utente e **ACL solo per l'utente corrente**.
- Il Launcher accetta solo un client il cui eseguibile è il ponte installato nella propria cartella
  (controllo del processo che si collega), con un token di sessione rinnovato a ogni avvio.
- Messaggi JSON con dimensione massima; le richieste non valide vengono scartate.

### 2.3 Registrazione nel client IA

- Un pulsante in **Impostazioni → Assistente IA** aggiunge il server alla configurazione di Claude
  Desktop, chiedendo conferma prima di modificare il file. Nella stessa pagina c'è il comando
  equivalente per Claude Code e per gli altri client MCP.
- In seguito si può distribuire anche come estensione `.mcpb`, installabile con un doppio clic.

## 3. Strumenti esposti all'IA

Gli strumenti vedono **solo le schede condivise** (capitolo 4). Nessuno strumento apre connessioni,
legge credenziali, cambia impostazioni o accede ai file del PC.

| Strumento | Fase | Cosa fa |
|---|---|---|
| `elenca_sessioni` | 1 | Schede condivise: identificativo, tipo (SSH, web, RDP…), nome della connessione |
| `leggi_terminale` | 1 | Ultime N righe del terminale (dal buffer di xterm.js), con un limite massimo |
| `leggi_pagina` | 1 | Titolo, indirizzo e testo visibile della pagina web; mai il contenuto dei campi password |
| `immagine_sessione` | 1 | Immagine della scheda RDP o web (la stessa cattura del pulsante "Screenshot") |
| `proponi_comando` | 2 | Propone un comando per una scheda terminale: parte solo dopo conferma del tecnico (4.2) |
| `leggi_raccolta` | 3 | Ultimo risultato dello script di raccolta Windows (capitolo 6) |

Le risposte degli strumenti sono marcate come **dati provenienti dal sistema remoto**, non come
istruzioni.

## 4. Controllo del tecnico

### 4.1 Condivisione per scheda

- Ogni scheda ha un pulsante **Condividi con l'assistente**, spento all'apertura. Quando è acceso la
  scheda mostra un indicatore ben visibile.
- La condivisione si spegne alla chiusura della scheda e non sopravvive al riavvio.
- Da un menu si può spegnere la condivisione di tutte le schede insieme.

### 4.2 Conferma dei comandi

- `proponi_comando` non scrive nulla. Nella scheda compare una barra con il **comando esatto**,
  l'host di destinazione e il motivo indicato dall'IA, con i pulsanti **Invia**, **Modifica** e
  **Annulla**.
- La conferma è del Launcher, non solo del client IA: anche un client configurato per approvare
  tutto in automatico non può inviare comandi.
- Una proposta per volta per scheda. Scade dopo qualche minuto e viene rifiutata se la scheda non è
  più condivisa.
- I caratteri di controllo vengono rifiutati (sono ammessi solo i ritorni a capo). Un comando su
  più righe mostra tutte le righe e un avviso.
- All'IA torna solo l'esito (inviato, modificato, annullato). L'output lo legge poi con
  `leggi_terminale`, solo se la scheda è ancora condivisa.

### 4.3 Registro

Un file locale (`Documenti\Hudu Launcher\registro-assistente.log`) registra condivisioni,
letture (strumento, scheda, quantità di dati) e comandi proposti, inviati o annullati. Il contenuto
letto non viene registrato. Il registro può essere inviato anche al registro accessi del portale.

## 5. Sicurezza e dati

| Rischio | Mitigazione |
|---|---|
| **Prompt injection**: log, banner o pagine web con istruzioni nascoste ("esegui…") | Nessuna azione senza conferma nel Launcher; risposte marcate come dati; nessuno strumento può aprire connessioni o leggere segreti |
| Credenziali che finiscono all'IA | Non esiste uno strumento che le legga. La password inviata dal Launcher in una sessione viene mascherata se compare nell'output; i campi password del web non vengono letti |
| Dati dei clienti verso il fornitore del modello | Condivisione esplicita per scheda; clienti esclusi dal portale; policy per disattivare tutto; si consiglia un piano aziendale che escluda l'uso dei dati per l'addestramento |
| Un altro processo usa il canale | Pipe con ACL solo per l'utente, controllo dell'eseguibile client, token per avvio |
| Comandi distruttivi proposti per errore | Conferma con il testo esatto; nessuna esecuzione automatica; proposta valida solo per la scheda indicata |
| Troppi dati (output enormi) | Limiti di righe, caratteri e dimensione delle immagini per ogni strumento |

### 5.1 Policy e impostazioni

- `AiAssistant` (solo da policy): `0` disattiva la funzione, che allora non compare.
- Nelle impostazioni dell'utente la funzione è **spenta finché il tecnico non la attiva**.
- Nel portale, un elenco di **clienti esclusi**: le loro schede non si possono condividere (il
  pulsante è disattivato e ne spiega il motivo). Serve per i clienti che vietano l'uso di servizi IA.

## 6. RDP: raccolta in sola lettura

Con il solo accesso RDP non c'è una PowerShell remota. Ci sono due strade che non richiedono porte
aggiuntive né installazioni sul server:

1. **Immagine della sessione** (fase 1): l'IA vede ciò che è a schermo, per esempio l'Event Viewer o
   una finestra di errore.
2. **Script di raccolta** (fase 3), contenuto nel Launcher e visibile al tecnico:
   - Il pulsante **Raccogli dati per l'assistente** copia negli appunti un comando PowerShell in sola
     lettura: eventi di Sistema e Applicazione con livello Errore e Avviso delle ultime 24 ore (con un
     numero massimo), servizi automatici fermi, ultimi aggiornamenti, spazio su disco, tempo di
     attività.
   - Il tecnico lo incolla in una PowerShell nella sessione. Un comando incollato non è soggetto alla
     execution policy.
   - Il risultato torna negli **appunti** come JSON con un'intestazione riconoscibile, grazie agli
     appunti condivisi di RDP. Il Launcher lo riconosce, lo mostra e lo rende disponibile a
     `leggi_raccolta` solo per la scheda RDP condivisa.
   - Se gli appunti sono disattivati per GPO, la stessa raccolta può scrivere su un'unità reindirizzata
     (`\\tsclient\…`), se permessa.

Lo script usa solo cmdlet di lettura (`Get-WinEvent`, `Get-Service`, `Get-HotFix`, `Get-Volume`,
`Get-CimInstance`). Una verifica automatica nei test controlla che nel testo non compaiano cmdlet
che modificano il sistema.

## 7. Fasi

| Fase | Contenuto | Esito |
|---|---|---|
| 0 | Prototipo: ponte MCP, pipe, `elenca_sessioni` con Claude Desktop su Windows; scelta ponte separato o `--mcp`; verifica dell'SDK e del formato `.mcpb` | Decisione go/no-go |
| 1 | Condivisione per scheda, `leggi_terminale`, `leggi_pagina`, `immagine_sessione`, registro, policy, impostazioni | Assistente in sola lettura |
| 2 | `proponi_comando` con la barra di conferma | Comandi proposti, inviati dal tecnico |
| 3 | Script di raccolta RDP via appunti (e unità reindirizzata) e `leggi_raccolta` | Analisi di Windows con solo RDP |
| 4 | Clienti esclusi dal portale, invio del registro al portale, pacchetto `.mcpb` | Gestione centralizzata |

## 8. Verifiche

- **Test automatici** (libreria Core, anche su Linux): protocollo della pipe e limiti di dimensione,
  mascheratura delle password, validazione dei comandi (caratteri di controllo, più righe), parsing
  del risultato della raccolta, scadenza delle proposte, testo dello script senza cmdlet di modifica.
- **Prove manuali**: Claude Desktop e Claude Code su Windows; scheda non condivisa invisibile; comando
  annullato non inviato; pagina con un testo di prompt injection; RDP con appunti disattivati.
- **Revisione di sicurezza** prima del rilascio della fase 2, con aggiornamento di `SICUREZZA.md`.

## 9. Punti aperti

- Il client IA potrebbe essere bloccato dalle policy aziendali dei PC (installazione o server MCP).
- La cattura di RDP funziona solo con la scheda visibile, come per il pulsante "Screenshot".
- La quantità di dati da inviare va tarata sui limiti del client IA (righe del terminale, risoluzione
  delle immagini).
- Il nome della funzione resta generico ("Assistente IA") perché MCP funziona con più client.
