<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/hero-dark.svg">
    <img src="docs/images/hero-light.svg" width="100%" alt="Hudu Launcher: Hudu fornisce inventario e credenziali al portale, il portale apre il Launcher per Windows, che raggiunge server e apparati attraverso un jump host RustDesk con un tunnel cifrato.">
  </picture>
</p>

<p align="center">
  <a href="../../releases/latest">Scarica il Launcher</a> ·
  <a href="docs/INSTALLAZIONE.md">Installazione</a> ·
  <a href="docs/ENTRA.md">Microsoft 365</a> ·
  <a href="docs/ARCHITETTURA.md">Architettura</a> ·
  <a href="docs/SICUREZZA.md">Sicurezza</a>
</p>

**Hudu Launcher** trasforma l'inventario di [Hudu](https://www.hudu.com) in un punto unico da cui
aprire le connessioni remote: si cerca un server, un firewall o uno switch e con un clic si apre la
sessione RDP, SSH, Telnet, web o di trasferimento file, già autenticata, anche dentro reti raggiungibili solo tramite un
jump host [RustDesk](https://rustdesk.com).

Hudu resta l'unica fonte di verità: indirizzi, credenziali e documentazione si aggiornano lì, e il
Launcher li usa senza duplicarli.

## Come funziona

1. **Il portale** (container Docker) legge da Hudu, in sola lettura, clienti, asset, IP dell'IPAM e
   nomi delle credenziali, e dalla rubrica di RustDesk i dispositivi da usare come jump host.
2. **Si cerca e si clicca**: il portale crea un link monouso `hudulauncher://` valido 30 secondi,
   che non contiene né indirizzi né password.
3. **Il Launcher per Windows** riceve il link, verifica l'utente con Microsoft 365 e scambia il
   link con i dati della connessione; solo in quel momento la password viene letta da Hudu.
4. **RustDesk apre un tunnel cifrato** fino al jump host nella rete remota (oppure la connessione
   parte diretta, se si è già in quella rete o in VPN) e la sessione si apre in una scheda.

Ogni connessione, e ogni credenziale consegnata, finisce nel registro accessi del portale.

## Funzionalità

- **Ricerca immediata** per cliente, nome, IP o hostname, con preferiti e connessioni recenti.
- **Desktop remoto integrato** con opzioni impostabili per tutti e per singolo asset (appunti,
  unità, stampanti, sessione `/admin`, WebAuthn, audio, tasti di Windows).
- **Barra dei comandi nelle schede**: riconnetti e disconnetti, Ctrl+Alt+Canc e altre combinazioni,
  digitazione del testo degli appunti, screenshot, zoom, adattamento alla finestra e sola
  visualizzazione; nel terminale copia e incolla, zoom, salvataggio dell'output e la password
  dell'accesso riscritta quando il server la chiede di nuovo (sudo, su…).
- **SSH e Telnet** in un terminale con evidenziazione configurabile (errori, interfacce, IP, MAC,
  prompt degli apparati di rete) e verifica delle chiavi host. Il banner del server e gli avvisi
  dell'accesso (per esempio la password in scadenza) compaiono colorati all'inizio del terminale.
  Ctrl+W arriva al server (cancella la parola); la scheda del terminale si chiude con Ctrl+Maiusc+W.
- **Accesso SSH con chiave** (SSH, SFTP e SCP), in tre modi: la chiave **allegata in Hudu** alla
  credenziale (file `.pem`, `.key`, `.ppk` o `id_*`; se ce n'è più d'una si sceglie quale usare, e una
  chiave protetta si apre con la password della credenziale); l'**agent SSH di Windows**, usato anche da
  1Password, Bitwarden e KeePassXC, che tiene le chiavi e firma per il Launcher; oppure un **file di
  chiave**: nella connessione rapida si legge dal disco al collegamento, senza copiarlo, e nelle
  connessioni salvate si importa cifrato come le password (ed esce solo nell'esportazione protetta da
  frase). Formati OpenSSH, PEM e PuTTY; ED25519, RSA (con firme SHA-2) ed ECDSA. Se la chiave non
  passa, il Launcher chiede la password.
- **Sessioni tmux e screen** dal pulsante Sessioni del terminale SSH: elenco delle sessioni sul
  server, nuove sessioni e chiusura. Ogni sessione si apre in una scheda collegata, sullo stesso
  collegamento SSH; chiudendo la scheda la sessione resta attiva sul server e si riaggancia.
- **File via SFTP, SCP e FTP** in una scheda a due pannelli, PC e server: caricare e scaricare file e
  cartelle (con i pulsanti o trascinando, anche da Esplora risorse), rinominare, eliminare, creare
  cartelle e cambiare i permessi. Dal terminale SSH il pulsante **File** apre la scheda collegata
  sullo stesso server. Con SFTP e SCP la modalità **Amministratore** opera con sudo e la password
  dell'accesso, per copiare direttamente nelle cartelle di sistema. L'FTP usa FTPS se il dispositivo
  lo offre e chiede conferma prima di collegarsi in chiaro; funziona solo in connessione diretta
  (rete del cliente o VPN), perché apre una seconda connessione su porte scelte al momento, che il
  tunnel RustDesk non può seguire.
- **Connessione rapida senza portale** (pulsante **+** accanto alle schede): RDP, SSH, Telnet,
  seriale, SFTP, SCP, FTP e pagine web verso un indirizzo scritto al momento, per la rete locale, la
  VPN o un PC senza internet. Utente e password restano solo in memoria per quella sessione.
- **Connessioni locali** nel pannello **Connessioni** a sinistra delle schede, come nei client più
  diffusi: cartelle, ricerca, doppio clic per connettersi, menu con il tasto destro, F2 e Canc,
  trascinamento per spostare. Si creano dal pannello o spuntando "Salva anche tra le connessioni"
  nella connessione rapida. La password si salva solo se lo chiedi, cifrata con Windows (DPAPI) per il
  tuo utente oppure, a scelta nelle Impostazioni, con la chiave del portale (vale su tutti i tuoi PC,
  con il tuo accesso Microsoft 365). Con i Documenti sincronizzati (OneDrive) le connessioni seguono il
  tecnico; una password salvata con Windows su un PC si scrive una volta anche sull'altro e poi vale su
  entrambi. Il pulsante **Aggiorna** (F5) rilegge il file e il portale; i cambiamenti fatti su un altro PC
  si vedono anche da soli. Sotto le connessioni locali ci sono **Preferiti** e **Recenti** del
  portale, solo con i nomi: il doppio clic apre l'asset nel portale e ti colleghi da lì, come sempre.
  Dal menu **⋯** del pannello si esportano tutte le connessioni (o una cartella dal tasto destro) e si
  importano: senza password il file è leggibile; con le password è cifrato per intero con una frase
  scelta al momento. L'importazione finisce in una cartella nuova, senza toccare quelle che ci sono.
  Chi arriva da Royal TS può convertire le sue esportazioni CSV (connessioni RDP, terminale e
  credenziali, password comprese) con [`tools/Convert-RoyalTsCsv.ps1`](tools/Convert-RoyalTsCsv.ps1):
  lo script crea un file cifrato con una frase, da importare dal menu **⋯**.
- **Console seriale (COM)** per switch, router, firewall e UPS: la porta si sceglie da sola, senza
  cercarla in Gestione dispositivi. Il Launcher preferisce il cavo console o l'adattatore USB-seriale
  usato l'ultima volta (riconosciuto anche se Windows gli cambia numero), scarta porte che non sono
  console (modem, Bluetooth, Intel AMT) e, se si collega il cavo con la finestra aperta, passa a
  quello. Velocità e formato (8N1…) si ricordano; dalla barra si cambiano al volo e si invia il Break.
- **WinBox (MikroTik)** aperto dal Launcher verso il dispositivo, con utente e password di Hudu.
- **Database Oracle**: il Launcher apre il tunnel e aggiunge la voce `HUDULAUNCHER_1` (poi `_2`…) in
  fondo al `tnsnames.ora` del tecnico, da scegliere nel proprio programma; la voce sparisce alla
  chiusura. **Altro**: qualsiasi servizio TCP, con indirizzo e porta da usare nel proprio programma.
- **Interfacce web** di firewall, NAS, iDRAC/iLO, vCenter aperte in una scheda del Launcher con il
  loro indirizzo vero (IP o FQDN, anche interno) attraverso il tunnel, oppure nel browser
  predefinito; opzioni per tutti e per singolo asset (certificati, finestre, download, accesso).
  Il pulsante **Accesso** compila utente e password con la credenziale di Hudu scelta, senza che
  la password si possa copiare.
- **Jump host esplicito**: il gateway RustDesk è quello scelto sull'asset, poi quello del cliente,
  poi quello scritto in Hudu (cliente o asset); altrimenti il portale chiede di sceglierlo. Si può
  indicare "nessun gateway" per una connessione o per un intero cliente senza RustDesk (solo
  connessioni dirette, senza avvisi), e "nessuna credenziale" quando va inserita a mano. RustDesk è
  facoltativo: senza, il portale offre solo la connessione diretta (dalla rete del cliente o in VPN).
- **Avvisi dei clienti dai flag di Hudu**: un flag messo sul cliente (per esempio *Critical* con la
  descrizione "intervento in corso, sentire il referente") compare in cima alla pagina del cliente,
  nell'elenco dei clienti e accanto ai suoi asset nei risultati. Per i tipi di flag scelti dagli admin,
  prima di collegarsi (o di preparare la cache offline) bisogna confermare di aver letto l'avviso: il
  portale non crea il biglietto senza la conferma, che resta nel registro. Serve Hudu 2.40 o successivo.
- **Indirizzi dall'IPAM di Hudu**, con segnalazione degli asset senza IP o con più IP da scegliere;
  si possono scegliere anche gli IP dello stesso cliente correlati all'asset (es. IP pubblico della WAN).
  Il tunnel va sempre all'IP (il jump host non deve risolvere nomi); nel browser integrato la pagina
  si apre con l'FQDN dell'IPAM o con il nome indicato, così certificato e nome tornano (vCenter, iDRAC).
- **Accesso alle pagine web** con la credenziale impostata sulla connessione (senza elenco da scegliere)
  e il **codice OTP** calcolato dal portale dal segreto salvato in Hudu.
- **Credenziali solo da Hudu**: si sceglie tra le password assegnate all'asset o collegate come
  *related*; i collegamenti si correggono in Hudu, non nel portale.
- **Editor a schede** per asset: connessione principale, connessioni aggiuntive e console suggerita da
  Hudu (modificabile, nascondibile, ripristinabile), ciascuna con le sue impostazioni avanzate.
  Nell'elenco il pulsante principale e, accanto, la seconda connessione o "Altre connessioni".
- **Modifiche in blocco** su più asset (gateway, credenziale, protocollo, visibilità).
- **Cache d'emergenza**: fino a N connessioni preparate in anticipo, tenute solo in memoria per un
  tempo limitato, utilizzabili anche senza internet.
- **Accesso con Microsoft 365** (Entra ID) con approvazione dei nuovi utenti nel portale, credenziale
  dell'app con certificato e accessi di emergenza locali con MFA.
- **Gruppi di tecnici** come in Hudu: ogni gruppo vede i clienti di un elenco dei *consentiti* (solo
  quelli) o dei *negati* (tutti tranne quelli); allo stesso modo un elenco dei layout di Hudu limita
  i tipi di asset che vede in tutti quei clienti (es. solo switch e firewall). Può avere o no la
  modifica delle connessioni e i collegamenti "Apri in Hudu". Il controllo è nel portale e vale anche per il Launcher. Utenti con
  ricerca, filtri e modifiche multiple; all'approvazione si sceglie il gruppo.
- **Deleghe di visibilità** (facoltative): un gruppo *responsabile*, senza essere amministratore, sceglie
  quali singoli asset vedono uno o più gruppi gestiti. Per ogni cliente l'amministratore decide se gli
  asset sono visibili o nascosti finché il responsabile non sceglie; una pagina riepiloga clienti e gruppi.
- **Credenziali personali** (facoltative, spente di default): per gli apparati dove ogni tecnico
  entra con il proprio utente (es. "Cliente - Domain Admin"). Il portale conosce solo nome, clienti
  e nome utente; password e segreto OTP si scrivono nel Launcher e restano cifrati sul PC del
  tecnico, nei Documenti, insieme a un backup delle impostazioni del Launcher. Si scelgono
  nell'editor come le password di Hudu; il portale propone quelle già create dai colleghi, mostra
  l'ultima sincronizzazione e ha una panoramica per gli amministratori (uso, rinomina, eliminazione).
- **Launcher distribuito dal portale**: MSI per utente (anche per Intune) incluso nell'immagine Docker,
  aggiornamenti automatici firmati, versione e ultimo uso per utente, versione minima obbligatoria.
- **Avvio rapido**: in background il Launcher tiene pronto l'accesso Microsoft 365 e, poco dopo
  l'avvio, carica e rilascia i componenti lenti al primo uso (WebView2, Desktop remoto, SSH), senza
  mostrare nulla.
- Il Launcher ricorda posizione e dimensione della finestra (anche ingrandita) tra un riavvio e l'altro.
- Tema chiaro, scuro o come Windows (nelle Impostazioni), interfaccia in italiano.

## Sicurezza in breve

- La chiave API di Hudu resta sul server, cifrata; il codice blocca qualsiasi richiesta verso Hudu
  che non sia una lettura.
- La connessione rapida (senza portale) non salva password: chi la usa scrive l'indirizzo e, se vuole,
  utente e password, che restano solo in memoria. Nelle connessioni locali salvate la password si
  ricorda solo a richiesta, cifrata con DPAPI per l'utente di Windows o con la chiave del portale, mai in
  chiaro; nei file esportati le password ci sono solo se lo si sceglie, e allora tutto il file è cifrato
  (AES-256-GCM, chiave dalla frase con PBKDF2-SHA256 a 600.000 passaggi). Gli amministratori
  possono spegnere tutto (`QuickConnect = 0`) o solo il salvataggio delle password (`LocalPasswords = 0`).
  Le chiavi SSH importate nelle connessioni seguono le stesse regole delle password; quelle allegate in
  Hudu si leggono al collegamento, solo per i Launcher che le usano, e non finiscono nella cache offline.
- Le password non vengono salvate: si leggono al momento della connessione (per le pagine web solo
  quella scelta, al clic su Accesso) e non si possono copiare né dal portale né dal Launcher.
- Ogni nuovo utente Microsoft 365 va approvato da un amministratore; gli utenti sono riconosciuti
  dall'object ID di Entra, non dall'email, e bloccarli toglie l'accesso entro un minuto.
- Per cambiare chiavi, accessi di emergenza e utenti un amministratore deve confermare la propria identità:
  la sessione aperta non basta. La chiave di Hudu va riscritta se cambia l'indirizzo del server.
- Le credenziali personali sono cifrate sul PC del tecnico (AES-256-GCM) con una chiave che il
  portale consegna solo al Launcher dello stesso utente, con un token Microsoft 365 valido: il file
  copiato da solo non si apre, e al portale non arriva nessuna password.
- Link monouso da 256 bit, legati all'utente e validi 30 secondi; il Launcher deve presentare anche
  un token Microsoft 365 dello stesso utente.
- Content Security Policy rigorosa, protezione CSRF, limiti per IP, blocco degli account, container
  non root in sola lettura.
- Analisi automatiche a ogni modifica: CodeQL, Semgrep, analizzatori .NET, controllo delle librerie
  vulnerabili e Dependabot.

I dettagli sono in [`docs/SICUREZZA.md`](docs/SICUREZZA.md).

## Requisiti

| Componente | Requisito |
|---|---|
| Hudu | Chiave API con accesso alle password |
| RustDesk | Facoltativo: Server Pro (rubrica condivisa e API) e client RustDesk sui PC. Senza, solo connessioni dirette |
| Identità | Tenant Microsoft Entra ID (Microsoft 365) |
| Portale | Host Docker dietro un reverse proxy o WAF con HTTPS |
| Launcher | Windows 10 o 11 (installazione per utente, senza diritti di amministratore) |

## Installazione rapida

- **Portale**: immagine `ghcr.io/nicolafilippetto/hudu-launcher/launcher-server` (`latest` o una
  versione, es. `1.1.0`) con [`server/docker-compose.yml`](server/docker-compose.yml).
- **Launcher**: dal menu **Launcher** del portale (MSI per utente, anche per Intune), poi si
  aggiorna da solo dal portale. Gli stessi file sono nelle [Release](../../releases/latest), con
  `SHA256SUMS.txt`.

Installer e immagine hanno un'attestazione firmata di GitHub che prova da quale pipeline e da quale
commit provengono:

```bash
gh attestation verify HuduLauncher-win.msi --repo nicolafilippetto/hudu-launcher
gh attestation verify oci://ghcr.io/nicolafilippetto/hudu-launcher/launcher-server:latest --repo nicolafilippetto/hudu-launcher
```

La guida completa (chiavi API, reverse proxy, firewall, distribuzione con Intune) è in
[`docs/INSTALLAZIONE.md`](docs/INSTALLAZIONE.md); la configurazione di Microsoft 365 passo per passo
è in [`docs/ENTRA.md`](docs/ENTRA.md).

## Contenuto del repository

| Cartella | Cosa contiene |
|---|---|
| [`server/`](server) | Portale web e API (ASP.NET Core 11, SQLite), Dockerfile, `docker-compose.yml`, test |
| [`connector/`](connector) | Launcher per Windows (WPF .NET 11), installer Velopack, test |
| [`docs/`](docs) | Installazione, Microsoft 365 (Entra ID), architettura, sicurezza |
| [`tools/`](tools) | Script di supporto (conversione delle esportazioni di Royal TS) |

## Sviluppo

Serve il .NET SDK 10.

```bash
# Portale: test e avvio locale (http://localhost:5080, dati in server/src/Launcher.Server/local-data)
cd server
dotnet test
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Launcher.Server --urls http://localhost:5080

# Launcher: test della logica (anche su Linux) e compilazione
cd connector
dotnet test tests/Launcher.Connector.Tests
dotnet build src/Launcher.Connector -c Release
```

Il Launcher si compila anche su Linux ma si esegue solo su Windows. Le pipeline GitHub eseguono i
test e le analisi di sicurezza a ogni modifica; un tag `vX.Y.Z` pubblica l'immagine Docker e
l'installer nelle Release.

## Contribuire

Segnalazioni e proposte sono benvenute tramite issue e pull request. Le vulnerabilità vanno
segnalate in privato, come spiegato in [`SECURITY.md`](SECURITY.md).

## Licenza

[MIT](LICENSE).

Progetto indipendente, non affiliato a Hudu Technologies né a RustDesk: i nomi appartengono ai
rispettivi proprietari e sono usati solo per indicare con cosa si integra.
