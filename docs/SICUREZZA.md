# Hudu Launcher — Scheda di sicurezza

Per il team Cyber: cosa custodisce il sistema, come lo protegge e come viene verificato.
Stato: dicembre 2026.

## 1. Cosa custodisce il server

| Dato | Dove | Protezione |
|---|---|---|
| Password dei clienti | **Non salvate.** Lette da Hudu solo al momento della connessione, consegnate al Launcher e scartate | Mai su disco, mai nei log |
| Elenco asset, IP, nomi delle credenziali e nomi utente | Cache SQLite nel volume Docker | Solo metadati, nessun segreto |
| Chiave API di Hudu, token RustDesk, password di connessione RustDesk, chiave privata del certificato Entra | Database, **cifrati** (ASP.NET Data Protection, AES) | Le chiavi di cifratura sono a loro volta cifrate (AES-GCM) con la chiave master, fuori dal database (Docker secret, file 400 di proprietà del container) |
| Credenziali personali dei tecnici | **Password e segreti OTP solo sul PC del tecnico**, in `Documenti\Hudu Launcher\credenziali-personali.hlvault`. Nel portale solo nome, clienti, nome utente e data di salvataggio | File cifrato AES-256-GCM con una chiave di 256 bit per utente, conservata nel portale cifrata con Data Protection (chiave master) |
| Account admin di emergenza | Database (ASP.NET Identity) | Password con hash PBKDF2, MFA TOTP obbligatoria, codici di recupero monouso |
| Registro accessi | Database | Chi, cosa, quando, da quale IP; conservazione configurabile |

Senza la chiave master, il database copiato non permette di leggere i segreti.

## 2. Hudu: solo lettura

La chiave API di Hudu non si può limitare alla sola lettura. Il blocco è quindi nel codice: il
client HTTP verso Hudu ha un filtro (`ReadOnlyHandler`) che **rifiuta qualsiasi richiesta che non
sia GET** prima che parta, ed è verificato dai test automatici (POST, PUT, PATCH e DELETE bloccati).
Il portale non ha alcuna funzione di scrittura verso Hudu.

Mitigazioni consigliate lato Hudu: chiave dedicata solo a questo server, limitata all'IP pubblico del
server (se la licenza lo consente), rotazione periodica, alert sugli accessi API.

## 3. Chi può fare cosa

- **Utenti Microsoft 365**: accesso con OIDC (codice + PKCE), solo dal proprio tenant. Al primo accesso
  l'utente resta **in attesa** e non vede nulla finché un amministratore non lo approva (come tecnico o
  admin). È riconosciuto dall'**object ID** Entra, immutabile, non dall'email; bloccato o rimosso perde
  portale e Launcher entro un minuto. La sessione dura al massimo le ore impostate dal login (scadenza
  assoluta: il ricontrollo di ogni minuto non la allunga). Non si possono approvare due utenti con la
  stessa email. In Entra restano consigliati assegnazione utente obbligatoria e Accesso condizionale
  con MFA: le due barriere sono indipendenti.
- **Gruppi**: ogni tecnico è in un solo gruppo (gli amministratori in nessuno: vedono tutto). Il
  gruppo ha un elenco di clienti *consentiti* (vede solo quelli) o *negati* (vede tutti gli altri,
  compresi i clienti nuovi di Hudu), un elenco di layout consentiti o negati che si somma ai clienti
  (un asset si vede solo se si vedono il suo cliente e il suo layout; l'elenco dei negati vuoto,
  predefinito, vuol dire tutti i layout) e due permessi: modificare le connessioni e vedere i collegamenti
  "Apri in Hudu". Il controllo è lato server in un punto solo (`AccessService`, applicato a ogni
  lettura dell'inventario per utente): ricerca, pagine, editor, modifiche in blocco, preferiti,
  creazione **e riscatto** dei biglietti, cache offline e accesso web. Un cliente fuori dal gruppo
  o di un layout escluso risponde come inesistente; un cambio di gruppo vale dalla richiesta successiva, anche per un
  biglietto già emesso. Per i gruppi ristretti (es. consulenti esterni) conviene l'elenco dei
  consentiti: un cliente nuovo resta invisibile finché non lo si aggiunge. Ogni modifica a gruppi e
  appartenenze è nel registro (`group.*`, `user.group`).
- **Deleghe di visibilità**: i membri di un gruppo responsabile, senza essere amministratori, scelgono
  quali asset vedono i gruppi gestiti. La delega **può solo restringere**: clienti e layout del gruppo
  valgono sempre. Il responsabile agisce solo su clienti e asset che vede lui e solo sui gruppi della sua
  delega; non cambia membri, permessi o configurazione. Un gruppo gestito non può essere responsabile, e
  nemmeno il gruppo predefinito, dove finiscono i nuovi utenti. Il filtro è lo stesso dei gruppi
  (`AccessService`): un asset escluso risponde come inesistente ovunque, anche al riscatto di un biglietto
  già emesso; un cliente nascosto senza asset scelti non mostra nemmeno il nome. Il gateway del cliente non
  si modifica da un gruppo gestito. I clienti fuori dalla delega seguono solo gli elenchi dei gruppi: toglierne uno lo
  mostra **per intero** a chi lo ha in elenco (il portale chiede conferma e la pagina indica quali gruppi);
  *Nascondi ai gruppi* lo toglie anche dagli elenchi. Togliere un gruppo o eliminare la delega **non riapre**
  nulla: i clienti che limitava escono dagli elenchi dei gruppi. I clienti nuovi di Hudu, se l'amministratore lo attiva, entrano con gli asset
  nascosti nella stessa transazione della sincronizzazione; quelli tolti non rientrano. Tutto è nel registro (`delegation.*`, `visibility.update`). Limiti: le connessioni già preparate nella cache
  offline di un Launcher restano fino alla scadenza, e la delega **non isola la rete**: con una credenziale
  valida su più server, da un asset visibile si possono raggiungere gli altri. Usare credenziali dedicate.
- **Credenziali personali** (spente di default, Impostazioni → Credenziali personali): il tecnico
  scrive utente, password e segreto OTP nel Launcher, mai nel portale. Il file locale è cifrato con
  AES-256-GCM; i dati autenticati comprendono l'identificativo della cassaforte dell'utente, quindi
  un file di un altro utente, o modificato, viene rifiutato. La chiave non è sul PC: il Launcher la
  chiede a `/api/connector/personal/key` con il token Microsoft 365 dell'utente (stesso controllo
  degli altri endpoint del Launcher: utente approvato e non bloccato), la usa per la sola
  operazione e poi la azzera. Un utente bloccato non apre più il proprio file; le connessioni già
  preparate nella cache offline restano solo in memoria e scadono come le altre. Il portale riceve dal Launcher solo
  l'elenco (identificativo, nome utente, presenza dell'OTP); una credenziale eliminata nel portale
  viene tolta dal file alla sincronizzazione successiva, come quelle di clienti che il tecnico non
  vede più (cambio di gruppo); di una credenziale fuori dal gruppo il portale non rivela nemmeno il
  nome. Un utente rimosso perde la chiave (se rientra riparte da un file nuovo); se cambia email in
  Microsoft 365 la cassaforte lo segue, perché l'utente si riconosce dall'object ID. Il codice OTP
  si calcola nel Launcher.
  Non vale per gli accessi di emergenza (servono il biglietto e il token 365). Si salvano anche le
  impostazioni del Launcher (registro HKCU e host SSH conosciuti), per ritrovarle su un PC nuovo.
  Nel registro: `personal.key` (al massimo una voce ogni tanto per utente), `personal.sync`,
  `personal.save`, `personal.rename`, `personal.companies`, `personal.remove`.
- **Accessi di emergenza**: utenti locali, sempre admin, password + MFA TOTP, solo da reti interne: la
  rete si controlla alla password, ai passi MFA e a ogni richiesta della sessione (al massimo 4 ore).
  Cambio password o MFA chiudono le sessioni aperte (security stamp) e anche i passi MFA a metà: chi
  conosceva la vecchia password non può configurare la propria app di autenticazione dopo un reset. I
  codici MFA errati contano per il blocco anche alla prima configurazione. La compilazione delle pagine
  web degli admin di emergenza ricontrolla a ogni richiesta che la rete sia ancora tra quelle ammesse.
- **Conferma d'identità per le operazioni delicate**: la sessione di un amministratore, da sola, non basta per
  cambiare le chiavi e le regole di accesso (Impostazioni: Microsoft 365, Hudu, RustDesk, Portale), gli accessi
  di emergenza, né per approvare un utente o cambiarne il ruolo. Serve un'autenticazione degli ultimi **15 minuti**:
  con Microsoft 365 si reinseriscono le credenziali da Microsoft, con l'accesso di emergenza il codice dell'app
  (gli errori contano per il blocco dell'account). Così una sessione rubata, o un PC lasciato aperto, non permette
  di portarsi via le chiavi o di crearsi un altro accesso. Il controllo è sul server, a ogni richiesta; in
  Impostazioni e Accessi di emergenza vale da solo anche per le operazioni aggiunte in futuro. L'orario è nel cookie cifrato della sessione e il rinnovo di
  ogni minuto non lo sposta. Se il token di Entra contiene `auth_time` ([ENTRA.md](ENTRA.md#5-manifest-e-token)) vale
  l'orario firmato da Microsoft; senza, il portale chiede comunque le credenziali ma non può verificarlo, e la pagina di
  stato lo segnala. Bloccare o rimuovere un utente non chiede conferma, per restare immediato. Nel registro: `identity.confirm`.
- **Chiavi legate al loro server**: la chiave di Hudu e il token di RustDesk valgono per l'indirizzo con cui sono
  stati inseriti. Se cambia il server (schema, nome o porta) vanno riscritti, altrimenti non si salva nulla: non
  si può far inviare la chiave salvata a un altro indirizzo.
- **Connessioni aggiuntive e console**: solo indirizzi che Hudu associa all'asset (IP e FQDN dell'IPAM,
  compresi gli IP correlati all'asset, solo se sono nell'IPAM dello stesso cliente,
  campi del layout, console di Hudu); gateway scritti a mano solo dalla rubrica RustDesk, e un gateway
  che nella rubrica non c'è più (dispositivo tolto, ID cambiato) non riceve il tunnel né la password
  RustDesk: resta solo la connessione diretta. L'elenco della rubrica lo vede solo chi può modificare le
  connessioni. La password
  di Hudu parte solo verso indirizzi di Hudu: connessioni salvate prima con un host diverso si aprono
  senza credenziale. Ogni modifica registra host, credenziale e gateway delle connessioni.
  Il tunnel va sempre all'IP; il "nome per il browser" (FQDN) cambia solo l'indirizzo della pagina: il
  proxy della scheda porta quel nome nel tunnel verso lo stesso IP, senza DNS, quindi non può far uscire
  traffico (né password) verso un altro host.
- **Avvisi dei clienti (flag di Hudu)**: letti in sola lettura (`flags`, `flag_types`) e mostrati come
  solo testo (l'eventuale HTML della descrizione viene tolto, lunghezza limitata). Se Hudu non risponde
  restano quelli già letti: un avviso non sparisce per un errore di rete. Per i tipi scelti dagli admin
  il controllo è sul server: `/api/connect` e `/api/offline` rispondono 409 con gli avvisi finché la
  richiesta non conferma ogni flag da confermare, uno per uno (un flag nuovo chiede una nuova conferma).
  La risposta riguarda solo clienti che l'utente già vede. La conferma va nel registro con il biglietto
  (`ticket.create`, `offline.prepare`: "avviso confermato").
- **Codici OTP**: se in Hudu la credenziale ha un segreto OTP, il portale calcola il codice del momento
  (TOTP, RFC 6238) solo quando il tecnico chiede l'accesso web; il segreto non lascia mai il portale e al
  Launcher arriva solo il codice, valido per pochi secondi. Nel registro `web.login` compare "+ codice OTP".
- **Credenziale del portale verso Entra**: certificato generato dal portale (RSA 3072, 2 anni); la chiave
  privata è cifrata nel database e non si scarica, in Entra c'è solo il certificato pubblico. Al login il
  portale firma un'asserzione valida 5 minuti invece di inviare un segreto.
- **Launcher (Windows)**: per ricevere una credenziale serve un **biglietto** monouso (256 bit casuali,
  30 secondi, legato all'utente; nel database c'è solo l'hash) **e** un token Microsoft 365 dello stesso
  utente, ancora approvato nel portale, con scope dedicato. Un link `hudulauncher://` contraffatto non contiene host né credenziali e
  viene rifiutato. Appena ricevuto il link, il Launcher prenota il biglietto: la scadenza si porta a
  2 minuti una sola volta, per coprire il primo accesso 365 della giornata. La prenotazione non
  autentica nessuno e non rivela nulla (risponde sempre 204, con un proprio limite di richieste): il
  riscatto continua a richiedere il token 365 dello stesso utente.
- **Connessione diretta** (senza RustDesk): stesso biglietto e stessa autenticazione; il Launcher non
  riceve la password di RustDesk, che non gli serve.
- **WinBox, Oracle e Altro** (dalla 1.5.2; i Launcher precedenti ricevono 426): per WinBox il Launcher
  riceve la credenziale come per RDP e la passa a `winbox.exe` sulla riga di comando (visibile ai
  programmi dello stesso utente e agli EDR che registrano le righe di comando: rischio accettato).
  Per Oracle e Altro la password **non** viene inviata: il Launcher mostra solo utente e nome della
  credenziale di Hudu. Per Oracle scrive nel `tnsnames.ora` scelto dal tecnico solo un blocco
  delimitato in fondo al file (alias, `127.0.0.1` o l'host, porta, service name/SID validati) e lo
  toglie alla chiusura: il resto del file torna com'era (salvo l'a capo finale, se mancava). La
  scrittura avviene sul file stesso per non cambiarne i permessi; prima della prima modifica se ne
  tiene una copia del file senza blocchi del Launcher.
- **Cache d'emergenza offline**: il tecnico sceglie nel portale fino a N asset (N deciso dall'admin,
  predefinito 10; 0 = funzione spenta). Il Launcher, con biglietto e token 365 come sempre, riceve le
  connessioni dirette con le credenziali e le tiene **solo in memoria** per la durata impostata
  (predefinita 60 minuti): mai su disco, cancellate alla scadenza, chiudendo il Launcher o spegnendo il
  PC; un nuovo pacchetto sostituisce il precedente. Ogni preparazione e ogni asset consegnato sono nel
  registro (`offline.prepare`, `offline.redeem`).
- **Connessione rapida** (senza portale): il tecnico scrive indirizzo o porta seriale e,
  se vuole, utente e password; nessuna richiesta al portale, a Hudu o a RustDesk, e quindi nessuna
  voce nel registro del portale (resta il registro locale del Launcher, senza password). Le password
  restano solo in memoria per la scheda e non si salvano; si ricordano solo protocollo, adattatore
  seriale e velocità (registro HKCU). Valgono le stesse protezioni delle altre connessioni: chiavi
  host SSH verificate (con un nome proprio, separato da quelli del portale), FTPS prima dell'FTP in
  chiaro, certificati web da confermare. Gli indirizzi web con utente e password e gli schemi diversi
  da http/https sono rifiutati; il nome della porta seriale deve essere `COMn`. Gli amministratori la
  spengono con il criterio `QuickConnect = 0` (HKCU o HKLM `Software\Policies\HuduLauncher`).
- **Connessioni locali salvate**: cartelle e connessioni stanno in `Documenti\Hudu Launcher\connessioni.json`,
  accanto alla cassaforte delle credenziali personali (JSON leggibile: nomi, indirizzi, utenti, note): se i
  Documenti sono sincronizzati con OneDrive o reindirizzati, le connessioni seguono il tecnico su un altro PC. La password si salva solo se il tecnico spunta
  "Ricorda la password", cifrata con **DPAPI** (ambito utente) e con l'Id della connessione come
  entropia: copiata in un'altra connessione, su un altro PC o in un altro profilo non si apre. Se il
  tecnico sceglie nelle Impostazioni la **chiave del portale**, la password si cifra invece con
  AES-256-GCM e una chiave derivata (HKDF-SHA256, scopo dedicato) da quella della cassaforte personale,
  che il portale dà solo al token Microsoft 365 dell'utente (`/api/connector/personal/key`, stesso
  controllo e stesso registro delle credenziali personali; serve che siano attive nel portale).
  Identificativo della cassaforte e Id della connessione sono dati autenticati: la password non si
  sposta su un'altra connessione né su un altro utente. Vale su ogni PC dell'utente, la chiave resta in
  memoria solo il tempo di cifrare o decifrare, e se non arriva la password non si salva (nessun
  ripiego silenzioso su DPAPI). Le password già salvate restano nel modo in cui sono state salvate. Una
  password in chiaro trovata nel file viene scartata. Si decifra solo al momento di connettersi e resta
  in memoria per la scheda; i duplicati non copiano la password. Con Windows ogni PC ha la sua copia
  cifrata: se il file è sincronizzato (OneDrive) e la password non si legge su un altro PC, scriverla lì
  aggiunge la copia di quel PC (fino a 8) senza togliere le altre, così vale su tutti; se si legge ed è
  diversa (password cambiata) restano solo la nuova copia, perché le altre contengono quella vecchia.
  Nessuna copia rende le altre più deboli: ognuna si apre solo con il suo PC e il suo utente. Il file
  cambiato da fuori (un altro PC) si rilegge da solo, con il pulsante Aggiorna o prima di ogni
  salvataggio (si confronta l'impronta SHA-256): una modifica non cancella mai quelle fatte altrove, e un
  file che si sta ancora sincronizzando non si sovrascrive né si mette da parte. Il file si scrive su un temporaneo e
  si sostituisce tenendo la copia precedente (`.bak`); un file illeggibile non si sovrascrive, si mette
  da parte e si riparte dalla copia; un file di un Launcher più recente si usa in sola lettura. Le
  connessioni del portale non finiscono mai in questo file. Con `QuickConnect = 0` il file non si legge
  nemmeno; con `LocalPasswords = 0` le password non si salvano e quelle salvate prima del criterio (anche
  le chiavi SSH) non si usano più. Se il criterio `LocalPasswordsPortal = 1` impone la chiave del portale
  e il portale non è configurato, non si salva niente (nessun ripiego su Windows).
- **Preferiti e recenti del portale nel pannello**: il Launcher chiede `POST /api/connector/connections`
  con il token Microsoft 365 dell'utente (stessa autorizzazione delle altre chiamate del Launcher,
  limite di richieste personale): firmato da Entra, del tenant del portale, con lo scope del Launcher e
  di un utente approvato, controllato a ogni richiesta (un utente bloccato o tornato in attesa è fuori
  subito). Non accetta la sessione del browser né l'accesso di emergenza locale, e la risposta non si
  conserva in cache (`no-store`). Il portale risponde solo con nomi (asset, cliente, protocollo) degli
  asset che l'utente vede, già filtrati dai suoi gruppi: nessun indirizzo, gateway o credenziale.
  L'elenco resta in memoria, mai nel file delle connessioni. Il doppio clic apre il portale nel browser
  sull'asset e il tecnico si collega da lì come sempre: nessuna nuova strada per ottenere credenziali.
  Il token si chiede in modo silenzioso; la finestra di accesso compare solo su richiesta del tecnico.
- **Chiavi SSH** (SSH, SFTP e SCP): la chiave privata non compare mai nei registri né nel file delle
  connessioni in chiaro. Tre provenienze:
  - **Allegata in Hudu alla credenziale**: il portale elenca gli allegati (solo metadati, in memoria
    per due minuti, perché Hudu non li filtra per credenziale) e scarica, al momento della
    connessione, solo i file della credenziale con nome da chiave (`.pem`, `.key`, `.ppk`, `.openssh`,
    `id_*`, mai `.pub`), fino a 5 e 32 KB l'uno, scartando ciò che non è una chiave privata. Sempre e
    solo GET; se Hudu risponde con un redirect verso l'archivio dei file, il redirect si segue a mano e
    la chiave API va solo all'indirizzo di Hudu. Le chiavi viaggiano nella risposta del biglietto
    come la password, solo ai Launcher che le sanno usare (dalla 1.7.4), mai nella cache offline, e il
    portale non le salva. Nel registro c'è il numero di chiavi consegnate. Nel Launcher restano in
    memoria per la scheda; con più chiavi il tecnico sceglie quale usare, una chiave protetta si apre
    con la password della credenziale.
  - **Agent SSH di Windows** (named pipe `openssh-ssh-agent`, la stessa di 1Password, Bitwarden e
    KeePassXC; un'altra pipe con il valore di registro `SshAgentPipe`): la chiave privata non entra
    mai nel Launcher, che manda all'agent i dati da firmare e riceve la firma. Nelle connessioni
    salvate si ricorda solo l'impronta SHA256 della chiave scelta. Risposte dell'agent limitate (256
    KB, 1000 chiavi), un collegamento per richiesta; certificati e chiavi hardware `sk-` non si usano.
  - **File di chiave**: nella connessione rapida il file si legge dal disco a ogni collegamento e non
    si copia da nessuna parte. Nelle connessioni salvate la chiave (con la sua passphrase) si importa
    e si cifra come le password, con DPAPI o con la chiave del portale, usando un identificativo
    diverso da quello della password (una copia spostata al posto dell'altra non si apre); una chiave
    trovata in chiaro nel file si scarta. Con `LocalPasswords = 0` le chiavi non si importano (resta
    l'agent). Nell'esportazione la chiave c'è solo nel file cifrato con la frase, mai in quello
    leggibile.
  Per RSA il Launcher firma con SHA-2 (`rsa-sha2-512`, `rsa-sha2-256`) prima di `ssh-rsa`. La chiave si
  prova per prima; la password, se c'è, resta come seconda possibilità e per sudo. Con l'accesso a
  chiave senza password, la modalità Amministratore della scheda File chiede la password di sudo una
  volta (vuota se sudo non la vuole) e la tiene solo in memoria. Il file delle connessioni con chiavi
  passa alla versione 2: un Launcher precedente lo apre in sola lettura, senza perdere niente.
- **Esportazione e importazione delle connessioni locali**: senza password il file (`.hlconn`) è JSON
  leggibile e non contiene né le password cifrate né le date d'uso. Con le password il tecnico sceglie
  una frase (almeno 12 caratteri, scritta due volte) e **tutto** il contenuto (cartelle, indirizzi,
  utenti, note e password) è cifrato con AES-256-GCM; la chiave viene dalla frase con PBKDF2-SHA256 a
  600.000 passaggi e sale casuale. Formato e parametri della derivazione sono dati autenticati: un
  file modificato, o con i parametri abbassati, non si apre (in importazione si accettano da 100.000 a
  5.000.000 passaggi). All'importazione ogni elemento riceve un Id nuovo, il contenuto finisce in una
  cartella nuova (niente si sovrascrive), le stesse regole del file locale scartano ciò che non è valido
  e le password si cifrano di nuovo come quelle del PC (Windows o portale). Con `LocalPasswords = 0`
  le password non si esportano né si importano. La frase non si recupera: va comunicata a parte, mai
  insieme al file.
- **Aggiornamenti del Launcher**: il portale distribuisce il Launcher incluso nella sua immagine (senza
  portale si usa l'ultima Release di GitHub del repository da cui è compilato), ma
  il Launcher installa un aggiornamento solo se il feed (con gli hash dei pacchetti) è firmato con la
  chiave ECDSA P-256 della pipeline, che esiste solo nei segreti di GitHub. Dalla 1.5.11 la pipeline
  aggiunge una seconda firma **ML-DSA-65** (post-quantistica, FIPS 204): i Launcher con quella chiave,
  su un Windows che la sa verificare, chiedono entrambe le firme, e togliere la seconda non basta a
  far accettare il feed; sui Windows senza ML-DSA vale la sola ECDSA. Velopack verifica poi gli
  hash di ciò che scarica. Chi controllasse il portale non potrebbe distribuire un Launcher
  modificato. I file del Launcher sono serviti in sola lettura, solo con i nomi e i tipi previsti.
  Ogni Launcher comunica versione e PC; gli amministratori vedono chi usa cosa e possono imporre una
  versione minima (i più vecchi ricevono 426 prima che il biglietto venga consumato).
- **Pagine web nel Launcher**: aprendo la pagina il portale non invia password, solo nome e utente
  delle credenziali proponibili (solo quelle collegate all'asset in Hudu, assegnate o *related*,
  dello stesso cliente) e un'autorizzazione firmata per quella scheda (10 ore, legata a utente, asset,
  connessione e credenziali). Con "Accesso" il Launcher chiede la password della sola credenziale
  scelta: servono l'autorizzazione e un token 365 dello stesso utente ancora approvato (o, per gli
  admin locali, lo stesso indirizzo); opzione dell'asset e credenziali si ricontrollano in quel
  momento, la password si legge da Hudu nel container (la chiave API non esce mai) e ogni richiesta
  è nel registro (`web.login`, rifiuti in `web.login.reject`). Il Launcher la scrive solo nei campi
  di una pagina sull'host dell'asset, in HTTPS oppure all'esatto indirizzo HTTP configurato (stesso
  schema, host e porta: una pagina che scende da HTTPS a HTTP o un altro servizio HTTP sullo stesso
  host non la ricevono), e non la conserva; gli strumenti per sviluppatori sono spenti.
  Gli URL con utente e password vengono rifiutati. Ogni scheda ha un profilo del browser proprio (cookie
  separati tra clienti con gli stessi IP), cancellato alla chiusura salvo l'opzione "Ricorda per
  questo asset"; salvataggio password e compilazione automatica sono spenti. Il proxy SOCKS5 della
  scheda ascolta solo su `127.0.0.1` e porta nel tunnel unicamente host e porta dell'asset. I
  certificati non validi si accettano solo per l'host dell'asset, secondo l'opzione scelta
  (predefinito: chiedi e ricorda l'impronta, con avviso se cambia).

## 4. Difese dell'applicazione web

- Input validati lato server (IP/hostname, porte, ID RustDesk, opzioni da elenco chiuso, espressioni
  regolari compilate prima del salvataggio). Database interrogato solo con query parametrizzate (EF Core).
- Output sempre codificato (Razor), **Content Security Policy** senza script inline, frame vietati,
  HSTS, `nosniff`, `no-referrer`, isolamento tra origini.
- Token antiforgery su tutti i form e le API del portale; cookie `__Host-`, HttpOnly, Secure, SameSite.
- Limiti per IP: login, MFA e Setup 10 ogni 5 minuti; connessioni 30 e riscatti 120 ogni 5 minuti
  (più tecnici possono uscire dallo stesso NAT); aggiornamento da Hudu una volta al minuto per cliente.
  Le richieste respinte dai limiti, e quelle anonime rifiutate dalle API del Launcher (biglietti inventati), scrivono
  nel registro una sola riga per indirizzo ogni 5 minuti, con il conteggio. Blocco dell'account dopo 5 errori
  (password o MFA). Messaggi di errore che non rivelano se un utente esiste.
- Accesso di emergenza rifiutato se il proxy davanti al portale non è riconosciuto, o se il proxy
  fidato non invia `X-Forwarded-For` (in entrambi i casi l'IP reale non è verificabile e l'indirizzo
  privato del proxy farebbe sembrare interna una richiesta da internet). La dashboard admin lo segnala.
  Le intestazioni `X-Original-*` inviate dal client si scartano: le scrive solo il middleware dei proxy fidati.
- Il client verso Hudu non segue i reindirizzamenti (porterebbero la chiave API a un altro host). La
  dashboard admin segnala `AllowedHosts` non limitato e l'API di RustDesk in http.
- Upload solo di immagini raster riconosciute dal contenuto (niente SVG), richieste massimo 2 MB.
- Una richiesta non HTTPS riceve un errore generico: l'indirizzo del proxy è solo nel log del server.
- Container non root, filesystem in sola lettura, nessuna capability, nessuna shell.

## 5. Verifiche eseguite

| Tipo | Strumento | Esito |
|---|---|---|
| SAST C# | Analizzatori di sicurezza .NET (`AnalysisModeSecurity=All`), **attivi in ogni compilazione**: un avviso blocca la build | Server: nessun problema. Launcher: 1 avviso (ricerca delle DLL di sistema, CA5392) **corretto** |
| SAST multi-linguaggio e segreti | Semgrep 1.182 (regole C#, JavaScript, OWASP Top 10, segreti, Dockerfile, GitHub Actions) | 6 segnalazioni: 4 corrette (attesa sugli aggiornamenti Dependabot), 2 falsi positivi motivati nel codice → **0 aperte** |
| Dipendenze | `dotnet list package --vulnerable` + Dependabot | Nessuna libreria vulnerabile |
| DAST | OWASP ZAP 2.16.1, scansione attiva **con sessione da amministratore**, in modalità produzione | 1 difetto reale: il pulsante Esci non inviava il token antiforgery (logout in errore, nessun rischio CSRF perché la richiesta veniva rifiutata) → **corretto e coperto da test**. Altri avvisi analizzati: falsi positivi ("XSLT" dal testo "Microsoft 365") o comportamenti voluti (IP dei clienti mostrati ai tecnici autenticati) |
| Test automatici | 249 test server, 174 Launcher | Includono: conferma d'identità su ogni operazione delicata, chiavi legate al server, credenziali personali (spente di default e bloccate se spente, ciclo portale → Launcher → portale, eliminazione e pulizia dagli asset, nessun nome di clienti fuori dal gruppo, file cifrato rifiutato con chiave o utente diversi o se modificato), visibilità dei clienti per gruppo (consentiti e negati, anche al riscatto e offline) e permessi di modifica, deleghe di visibilità (asset forzati per ID, responsabile fuori dal proprio perimetro, biglietto già emesso), biglietti rubati/scaduti/riusati, token di altro tenant o senza scope, utenti in attesa o bloccati, asserzione del certificato, solo lettura verso Hudu, antiforgery, ruoli, autorizzazioni dell'accesso web (scadute, di altro utente, credenziali non proposte), versione minima del Launcher, firme del feed degli aggiornamenti (ECDSA e ML-DSA, anche con la seconda tolta), nomi di file non ammessi nel download |

In CI (GitHub Actions) girano a ogni modifica, e ogni settimana anche senza modifiche:

- **Semgrep** e controllo delle librerie vulnerabili (workflow *Sicurezza*);
- **CodeQL** con le regole di sicurezza estese su C#, JavaScript e workflow (workflow *CodeQL*);
- **revisione delle dipendenze** nelle pull request: blocca librerie o azioni con vulnerabilità note;
- gli analizzatori .NET, in ogni compilazione.

Ogni giorno il workflow *Versione pubblicata* controlla l'**ultima versione pubblicata**, cioè quella installata sui
server, e non il codice in sviluppo: confronta la versione di .NET con l'elenco ufficiale di Microsoft e cerca librerie
con vulnerabilità note. Se manca una correzione di sicurezza fallisce ogni giorno, con l'elenco dei CVE, finché
non si pubblica una versione nuova. GitHub manda l'email a chi ha creato il workflow o ne ha cambiato l'orario: verificare in
*Settings → Notifications → Actions* che gli avvisi siano attivi. GitHub sospende i controlli programmati dei
repository pubblici dopo 60 giorni senza attività.

Ultima revisione completa (novembre 2026, dopo pagine web integrate, accesso web da Hudu e
distribuzione del Launcher dal portale): Semgrep 0 segnalazioni, nessuna libreria vulnerabile o
deprecata, compilazione senza avvisi, revisione manuale dei nuovi endpoint (`/launcher/{file}`,
`/api/connector/web-login`, versione minima) e del codice del Launcher (proxy locale, compilazione
dell'accesso, aggiornamenti). Correzioni: il Launcher ignora le variabili d'ambiente di WebView2 che
potrebbero aprire una porta di debug sul browser integrato; tolti codice inutilizzato e gli script
di prova iniziali.

I risultati di Semgrep e CodeQL sono in **Security → Code scanning**. Le azioni di GitHub sono
fissate per hash del commit e Dependabot propone gli aggiornamenti dopo 7 giorni dall'uscita; per le librerie
gli aggiornamenti di sicurezza arrivano subito. Per le immagini Docker e l'SDK di .NET, dove Dependabot non distingue
quelli di sicurezza, il controllo è quotidiano e l'attesa è di un giorno.

Le librerie NuGet sono fissate anche dai lock file (`packages.lock.json`, uno per progetto): versione
esatta e hash di ogni pacchetto, comprese le dipendenze indirette. Nella pipeline e nell'immagine Docker
il restore è bloccato: un pacchetto diverso da quello registrato (stessa versione ma contenuto cambiato,
o una dipendenza indiretta risolta in un altro modo) fa fallire la build. Dependabot aggiorna i lock file
nelle sue pull request; dopo una modifica a mano di un `PackageReference` si rigenerano con
`dotnet restore --force-evaluate` sulla soluzione (`server/Launcher.slnx` o
`connector/Launcher.Connector.slnx`).

Copertura di Dependabot:

| Cosa | Dove | Note |
|---|---|---|
| Librerie del portale (ASP.NET Core, EF Core, QRCoder) e `dotnet-ef` | NuGet `/server` | Stessa versione principale di .NET |
| Librerie del Launcher (MSAL e broker WAM, WebView2, SSH.NET, FluentFTP, Velopack) | NuGet `/connector` | MSAL e broker insieme; `vpk` della pipeline segue Velopack |
| Immagini Docker di compilazione ed esecuzione | Docker `/server` | Correzioni mensili di .NET e del sistema, controllo quotidiano |
| Azioni di GitHub | `/.github/workflows` | Fissate per hash |
| Semgrep | pip `/.github/semgrep` | |
| xterm.js del terminale (file copiati nel Launcher) | npm `/connector/terminal` | La pipeline controlla che i file coincidano con la versione di `package.json`; dopo l'aggiornamento `connector/terminal/check.sh --copy` |
| SDK .NET (`global.json`), da cui viene anche il runtime incluso nel Launcher | dotnet-sdk `/`, `/server`, `/connector` | Correzioni mensili di .NET, controllo quotidiano |

Fuori da Dependabot resta solo ciò che non è nel repository: il runtime WebView2 sui PC dei tecnici
(si aggiorna con Edge), RustDesk e WinBox installati sui PC, il sistema operativo dell'host Docker.

Correzioni di dicembre 2026 (1.5.11): .NET 11.0.1 nel portale, nelle immagini Docker e nel runtime
del Launcher (avvisi di sicurezza .NET e ASP.NET Core del mese), `Microsoft.Bcl.Cryptography`
fissata alla versione corretta (arrivava vulnerabile da `Microsoft.IdentityModel.Tokens`), MSAL
4.93; `dotnet list package --vulnerable` senza segnalazioni.

## 6. Crittografia post-quantistica

Stato rispetto alla migrazione alla crittografia post-quantistica (NIST FIPS 203/204):

| Uso | Algoritmo | Stato |
|---|---|---|
| Segreti nel database, chiave master, biglietti, hash, TOTP | AES-256-GCM, SHA-256, HMAC, PBKDF2, 256 bit casuali | Già adeguati: la crittografia simmetrica a 256 bit resta sicura |
| Firma degli aggiornamenti del Launcher | ECDSA P-256 **+ ML-DSA-65** (dalla 1.5.11) | Doppia firma; la sola ECDSA vale solo sui Windows senza ML-DSA |
| TLS tra Launcher/browser e portale | Scambio di chiavi del proxy/WAF davanti al portale | Ibrido `X25519MLKEM768` quando il proxy lo supporta (OpenSSL 3.5+); sui PC Windows va attivato in Schannel (criterio *Ordine curve ECC*, build 26100.8514+) |
| TLS dal portale verso Hudu ed Entra | OpenSSL dell'immagine (Ubuntu 26.04) | Ibrido offerto di default, usato se il servizio lo supporta |
| Credenziale del portale verso Entra | RSA 3072 (asserzioni di 5 minuti) | In attesa del supporto di Entra; rischio basso (nessun dato da decifrare in seguito) |
| Tunnel RustDesk, RDP, SSH | Dipendono da RustDesk, Windows e dagli apparati | Fuori dal controllo del progetto |

Il rischio principale è "raccogli oggi, decifra domani" sul traffico che porta le password (TLS):
riguarda lo scambio di chiavi, non i certificati, che restano quelli attuali.

## 7. Rischi residui e raccomandazioni

- **Compromissione del server**: chi ottiene il controllo dell'host, o del processo nel container, può usare la
  chiave di Hudu: il portale deve poterla leggere per funzionare. La cifratura protegge le copie (backup, volume,
  database), non il server acceso. Per arrivarci dal web servirebbe una vulnerabilità di .NET che esegue codice;
  più realistici SSH, Portainer, un altro container dello stesso host, l'hypervisor o i backup. Mitigazioni, dalla
  più utile: chiave di Hudu **limitata all'IP del server** (altrove non funziona) e senza cancellazioni; uscita del
  container solo verso Hudu, Entra e RustDesk; host dedicato in DMZ; SSH e Portainer solo dalla rete di amministrazione,
  con MFA; aggiornamenti rapidi; chiave master separata dal backup del volume; avvisi sugli accessi API in Hudu e chiave
  da rigenerare subito in caso di dubbio.
- **Sessione di un amministratore**: chi la ruba non può cambiare chiavi, accessi e ruoli (serve la conferma d'identità),
  ma finché dura vede e apre le connessioni come lui. Mitigazioni: Accesso condizionale con dispositivo conforme,
  sessioni brevi, `/Admin` raggiungibile solo dalla rete interna (regola del WAF in [INSTALLAZIONE.md](INSTALLAZIONE.md)).
- **Compromissione di un account tecnico 365**: permette connessioni come quel tecnico. Mitigazioni:
  Accesso condizionale (MFA resistente al phishing, dispositivo conforme), assegnazione utenti al gruppo.
- **Accesso web compilato**: la password finisce nel campo della pagina dell'apparato, come se il
  tecnico la digitasse; le pagine con il pulsante "mostra password" la renderebbero visibile.
  L'opzione si può spegnere per tutti o per singolo asset.
- **Proxy locale delle pagine web**: finché la scheda è aperta, un altro programma sullo stesso PC
  potrebbe usare il proxy su `127.0.0.1` per raggiungere l'apparato, come già vale per la porta
  locale del tunnel RustDesk. Antivirus/EDR e PC gestiti.
- **PC del tecnico**: durante la sessione, e per la durata della cache offline, le credenziali sono in
  memoria del Launcher. Antivirus/EDR e Intune sui PC; durata e numero di asset offline limitati dall'admin.
- **Download del Launcher anonimo** (`/launcher/…`): serve perché il Launcher si aggiorna prima di
  avere un token. Espone solo file pubblici (gli stessi delle Release) e quindi la versione del
  portale; non si possono scaricare altri file. Consigliata una regola del WAF che limiti i
  download ripetuti dallo stesso indirizzo.
- **Aggiornamenti**: il Launcher installa solo feed firmati dalla pipeline e pacchetti con l'hash
  del feed. Le chiavi private (`LAUNCHER_UPDATE_KEY`, `LAUNCHER_UPDATE_KEY_MLDSA`) stanno solo nei segreti di GitHub: chi può
  modificare i segreti o i workflow del repository può firmare un aggiornamento. Proteggere
  l'account GitHub con MFA e limitare chi ha accesso in scrittura.
- **Tecnico che vuole leggere una password**: il Launcher non mostra né copia le password, ma resta
  un controllo contro gli errori, non contro un tecnico deciso sul proprio PC (che ha i diritti sul
  processo del Launcher). Le letture restano tutte nel registro (`ticket.redeem`, `web.login`).
- **Trasferimento file con sudo** (SFTP e SCP, modalità Amministratore): la password dell'accesso
  va a `sudo -S` nell'input del comando, mai nella riga di comando; i percorsi viaggiano in base64 e
  non diventano mai codice di shell. Il file da caricare passa da una cartella temporanea privata
  dell'utente (`mktemp -d`), cancellata subito dopo. Funziona solo dove l'utente può già usare sudo.
- **Download nella cartella del PC**: i nomi dei file del server diventano nomi validi su Windows
  e non escono dalla cartella scelta; se dentro di essa una cartella o un file da scrivere esiste già
  come collegamento simbolico o giunzione, il download si ferma invece di scrivere nella posizione
  a cui punta (la cartella scelta dal tecnico vale com'è; i segnaposto di OneDrive non sono collegamenti).
- **Password delle connessioni locali (DPAPI)**: proteggono dalla copia del file (backup, altro PC,
  altro utente), non da un programma che gira come lo stesso utente, che può chiedere a Windows di
  decifrarle (per questo le credenziali personali usano invece una chiave del portale). Sono pensate
  per il laboratorio e gli apparati senza portale; per le credenziali dei clienti usare il portale. Chi
  vuole escluderle usa il criterio `LocalPasswords = 0`. Le chiavi DPAPI dell'utente non viaggiano con i
  Documenti: su un altro PC le password si decifrano solo con un profilo mobile (dominio con profili
  mobili o AppData reindirizzata); altrimenti il Launcher lo segnala, le chiede al collegamento e si
  salvano di nuovo da Modifica. Con la chiave del portale valgono su ogni PC e un programma dell'utente
  non le apre da solo, ma vale quanto detto per le credenziali personali: chi controlla la sessione del
  tecnico mentre il token è valido può chiedere la chiave al portale.
- **Chiavi SSH importate nelle connessioni**: valgono le stesse considerazioni delle password locali
  (DPAPI protegge dalla copia del file, non da un programma dell'utente). Per le chiavi dei clienti
  meglio l'agent (il gestore delle chiavi chiede conferma e la chiave non esce) o la chiave allegata in
  Hudu, letta solo al collegamento.
- **File esportati con password**: la protezione è la frase. Una frase debole si indovina offline (i
  600.000 passaggi rallentano, non impediscono): usare una frase lunga e cancellare il file dopo
  l'importazione.
- **FTP**: senza FTPS utente, password e file viaggiano in chiaro. Il Launcher chiede prima la
  cifratura (AUTH TLS, prima di mandare utente e password) e si collega in chiaro solo dopo la
  conferma del tecnico, con un avviso nella scheda; i certificati autofirmati degli apparati si
  accettano una volta e si controllano alle connessioni successive, come le chiavi SSH.
- Un codice MFA resta valido nella sua finestra di ~30 secondi.
- **Credenziali personali**: proteggono dal furto del file (un infostealer che copia i Documenti
  non ha la chiave), non da chi controlla la sessione del tecnico mentre è connesso: con il token
  365 in uso potrebbe chiedere la chiave come farebbe il Launcher. Le richieste della chiave sono
  nel registro e limitate nel numero. Il file non è legato al PC: segue i Documenti (anche in
  OneDrive) e si apre ovunque il tecnico entri con il proprio account. Con due PC vale l'ultimo
  salvataggio: una credenziale salvata su un PC va salvata anche sull'altro. Un file che non si
  riesce a leggere non si cancella: si rinomina (`.non-leggibile-…`) e si riparte da uno vuoto.
- Consigliato prima del go-live: **penetration test indipendente** sull'istanza pubblicata dietro il WAF.
- Da tenere sotto controllo nel registro (meglio se inviato al SIEM): `ticket.reject`,
  `web.login.reject`, `launcher.outdated`, `ratelimit`, `identity.confirm` negati e accessi da indirizzi insoliti.
