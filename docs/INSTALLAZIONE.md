# Installazione e configurazione

Guida passo passo per mettere in funzione Hudu Launcher: server Docker, Microsoft 365, Hudu,
RustDesk e app Windows distribuita con Intune.

Indirizzo di esempio usato nella guida: `https://launcher.example.com`.

---

## 1. Registrazione dell'app in Microsoft Entra ID

Una sola registrazione serve sia al portale web sia all'app Windows. La procedura completa, con
i valori da inserire e i problemi frequenti, è in **[ENTRA.md](ENTRA.md)**. In breve:

1. Registrazione *single tenant* con indirizzo di ritorno Web `https://launcher.example.com/signin-oidc`.
2. Indirizzi per il Launcher (piattaforma *Mobile and desktop*): `ms-appx-web://microsoft.aad.brokerplugin/<client-id>`
   e `https://login.microsoftonline.com/common/oauth2/nativeclient`; *public client flows* spenti.
3. API esposta `api://<client-id>` con l'ambito `Launcher.Connect` (consenso *Admins only*).
4. Permessi delegati `openid`, `profile`, `email` e `Launcher.Connect`, con consenso amministratore.
5. Manifesto con `accessTokenAcceptedVersion: 2`.
6. Credenziale con **certificato** generato dal portale (sezione 4 di questa guida).
7. App aziendale con *assegnazione obbligatoria* al gruppo dei tecnici e, consigliato, Accesso
   condizionale con MFA.

**Chi entra lo decide anche il portale.** Al primo accesso con Microsoft 365 l'utente resta *in
attesa* (nessun accesso) finché un amministratore non lo approva in **Amministrazione → Utenti**,
come amministratore oppure come tecnico in un **gruppo** (Amministrazione → Gruppi), che decide
quali clienti e quali layout di asset vede e cosa può fare. Il gruppo *Default* (elenchi dei negati vuoti: tutti i clienti e tutti i layout)
è quello proposto all'inizio, e dopo l'aggiornamento contiene tutti i tecnici già approvati. Gli utenti sono riconosciuti dal loro *object ID* Entra, non
dall'email; bloccarli o rimuoverli toglie l'accesso al portale e al Launcher entro un minuto. Così
un errore di configurazione in Entra (ad esempio l'assegnazione obbligatoria dimenticata) non apre
il portale a tutto il tenant.

**Scegliere i singoli asset (facoltativo).** Quando più gruppi condividono gli stessi clienti ma non gli
stessi server, in **Amministrazione → Deleghe di visibilità**:

1. creare i gruppi come sempre, compreso quello dei responsabili (es. *Resp. area*), con i loro clienti,
   layout e permessi: il responsabile sceglie solo tra ciò che vede il suo gruppo;
2. creare la delega e indicare il gruppo responsabile e i gruppi gestiti;
3. nella scheda **Clienti** cercare e selezionare quelli da gestire, con gli asset **nascosti** o
   **visibili** di default. Vale anche per gli asset
   nuovi: con "nascosti" il riepilogo segnala quelli ancora da valutare;
4. se serve, attivare **Clienti nuovi di Hudu**: quelli che arrivano da quel momento entrano da soli nella
   delega e nei gruppi gestiti, con gli asset nascosti. I clienti già presenti restano come sono, e quelli
   tolti non rientrano. Anche il gruppo responsabile deve vederli per sceglierne gli asset: se usa l'elenco dei consentiti, i
   clienti nuovi vanno aggiunti anche lì, oppure conviene usare quello dei negati.

I clienti fuori dalla delega seguono le **regole dei gruppi**: chi li ha in elenco li vede per intero. La
scheda **Clienti** indica quali gruppi li vedono; *Regole dei gruppi* toglie i clienti selezionati dalla delega,
*Nascondi ai gruppi* li toglie anche dagli elenchi dei gruppi gestiti.

I responsabili trovano la pagina **Visibilità** nella barra in alto e il collegamento in ogni cliente.
Un gruppo è gestito da una sola delega, così non ci sono regole da sommare; un gruppo responsabile può
averne più di una. Il gruppo predefinito non può essere responsabile. Per i gruppi gestiti conviene
togliere *Modificare le connessioni*: le modifiche a un asset valgono per tutti i gruppi.

---

## 2. Chiavi API

### Hudu

**Admin → API Keys → New API Key**
- Nome descrittivo, es. `Launcher - connessioni - Prod`
- **Password access: abilitato** (serve al momento della connessione)
- La stessa chiave legge gli allegati (endpoint `uploads`, solo GET) per le chiavi SSH allegate alle
  credenziali: file `.pem`, `.key`, `.ppk` o `id_*` caricati nella credenziale in Hudu
- Se disponibile, limitare la chiave all'IP pubblico in uscita del server Docker
- Niente permessi di scrittura o cancellazione
- **Non** limitarla a un solo cliente: l'elenco delle relazioni (password *related* degli asset) non
  è disponibile alle chiavi limitate a un cliente

Documentare l'esistenza della chiave (scopo, data, rotazione) **senza** il valore.

### RustDesk Server Pro (facoltativo: senza RustDesk il portale usa solo connessioni dirette)

**Console web → Settings → Tokens → Create**
- Permesso **Address Book: lettura** (eventualmente anche *Device: lettura*)
- Indirizzo API: quello della console (es. `https://rustdesk.example.com` o la porta 21114)

### Password di connessione RustDesk

La password unica dei dispositivi va inserita nel portale (Impostazioni → RustDesk). Viene
consegnata all'app solo al momento della connessione.

---

## 3. Server Docker

Requisiti: host Linux con Docker e Docker Compose, raggiungibile dal WAF / proxy inverso, con accesso in
uscita a Hudu cloud, al server RustDesk e a `login.microsoftonline.com`.

```bash
mkdir -p /opt/launcher && cd /opt/launcher
# copiare qui server/docker-compose.yml dal repository

# Chiave master: cifra i segreti salvati. CONSERVARNE UNA COPIA come password in Hudu.
mkdir -p secrets
openssl rand -base64 32 > secrets/master_key
# Il container gira come utente non root (uid 1654): il file deve essere suo.
chown 1654:1654 secrets/master_key
chmod 400 secrets/master_key
```

Nel `docker-compose.yml` adattare:

| Voce | Valore |
|---|---|
| `ports` | IP interno dell'host raggiungibile dal WAF, es. `"10.0.0.50:8080:8080"` |
| `Launcher__TrustedProxies` | IP del WAF visto dal container |
| `AllowedHosts` | `launcher.example.com;127.0.0.1` |

```bash
docker compose pull      # immagine ghcr.io/nicolafilippetto/hudu-launcher/launcher-server
docker compose up -d
docker compose logs launcher | grep CONFIGURAZIONE   # token per la configurazione iniziale
```

L'immagine è pubblicata dalla pipeline GitHub a ogni release (tag `vX.Y.Z`): `latest` è sempre
l'ultima release, oppure si fissa una versione (`1.4.2`) o una serie (`1.4`). Il pacchetto è
pubblico: non serve `docker login`.

Il container gira **non root**, con filesystem in sola lettura, nessuna capability e senza shell.
I dati stanno nel volume `launcher-data` (database SQLite e chiavi cifrate).

### Prova interna prima della pubblicazione

Per provare il portale da rete interna, senza certificato né WAF, aggiungere nel compose:

```yaml
      Launcher__AllowHttp: "true"
      AllowedHosts: "*"
```

e aprire `http://<ip-server>:8080`. Funzionano configurazione iniziale, accesso admin locale,
impostazioni, sincronizzazione e home; il login con Microsoft 365 no (Entra accetta indirizzi di
ritorno `http` solo su localhost). **Togliere entrambe le righe prima della pubblicazione.**

Per provare anche il Launcher in questa modalità: *Impostazioni → Portale →* **Permetti agli admin
entrati con utente locale di usare il Launcher anche senza Microsoft 365**. Il Launcher, aperto dal
primo link del portale, chiede se usare `http://<ip-server>:8080` come portale (http è accettato
solo verso indirizzi IP interni). Le credenziali viaggiano in chiaro sulla rete interna: solo per prova.

### Portainer (in alternativa a `docker compose`)

**Add stack → Web editor**, con il compose di `server/docker-compose.yml` e due modifiche:

- segreto con **percorso assoluto** (Portainer non vede la cartella del compose):
  `file: /opt/launcher/secrets/master_key` (file `1654:1654`, permessi `400`);
- volume esistente dichiarato **esterno**, altrimenti Portainer ne crea uno vuoto e si perdono
  admin, MFA, impostazioni e chiavi (verificare il nome con `docker volume ls`):

```yaml
volumes:
  launcher-data:
    external: true
    name: launcher_launcher-data
```

Prima di avviare lo stack: `docker compose down` nella vecchia cartella (**senza `-v`**).
Aggiornamenti: **Update the stack** con **Re-pull image**. Non mettere la chiave master in una
variabile d'ambiente dello stack (sarebbe visibile in Portainer e in `docker inspect`).

### Firewall: porta 8080 solo dal WAF

Docker inoltra le porte pubblicate tramite FORWARD: ufw non le vede. Si filtra nella catena
`DOCKER-USER`, come per gli altri container (IP del container fisso, regole persistenti con
`netfilter-persistent`). Attenzione: **non** dichiarare `DOCKER-USER` in `/etc/ufw/after.rules`,
perché a ogni avvio di ufw verrebbe svuotata, cancellando anche le regole degli altri container.

1. Rete dedicata con sottorete libera (verificare con `docker network inspect $(docker network ls -q)
   --format '{{.Name}} {{range .IPAM.Config}}{{.Subnet}}{{end}}'`):
   `docker network create --driver bridge --subnet 172.28.0.0/24 launcher_net`
2. Nel compose/stack: porta solo sull'IPv4 del server (niente ascolto IPv6 `[::]`, che non passa da
   `DOCKER-USER`) e IP fisso:

```yaml
services:
  launcher:
    ports:
      - "10.0.0.50:8080:8080"
    networks:
      launcher_net:
        ipv4_address: 172.28.0.2

networks:
  launcher_net:
    external: true
```

3. Regole (accodate a quelle esistenti, senza toccarle) e salvataggio:

```bash
iptables -A DOCKER-USER -p tcp -s <IP-WAF> -d 172.28.0.2 --dport 8080 -j RETURN
iptables -A DOCKER-USER -p tcp -d 172.28.0.2 --dport 8080 -j DROP
netfilter-persistent save
```

4. Verifica: `iptables -L DOCKER-USER -n -v --line-numbers`, `ss -ltnp | grep 8080` (solo
   `10.0.0.50:8080`); da un PC qualsiasi `curl -m 5 http://10.0.0.50:8080/healthz` deve andare
   in timeout.

**Fail2ban**: non applicarlo al launcher a livello di host. Tutto il traffico arriva dall'IP del
WAF: un ban bloccherebbe tutti. Contro la forza bruta lavorano già i limiti per IP reale del
portale, il blocco account e le regole del WAF.

### WAF / proxy inverso

- Sito `launcher.example.com` con certificato valido, solo HTTPS
- Upstream: `http://<ip-host-docker>:8080`
- Inoltro delle intestazioni `X-Forwarded-For` e **`X-Forwarded-Proto: https`**
- Intestazione `Host` originale conservata (serve per l'indirizzo di ritorno del login 365)
- Corpo massimo delle richieste: 2 MB
- Se il portale risponde "Il portale va raggiunto in HTTPS tramite il proxy", il WAF non invia
  `X-Forwarded-Proto` o il suo IP non è in `Launcher__TrustedProxies`. L'indirizzo da inserire è nel
  log del portale: `docker compose logs launcher | grep "non HTTPS"`.
- `X-Forwarded-For` scritto dal WAF, non copiato da quello ricevuto: altrimenti chiunque può dichiarare
  un indirizzo interno.

### Prima di pubblicare su internet

- Nel compose **togliere** `Launcher__AllowHttp` e `AllowedHosts: "*"`; impostare
  `AllowedHosts: "launcher.example.com"` e `Launcher__TrustedProxies` con l'IP del WAF.
- In **Amministrazione** non deve comparire "Proxy non riconosciuto" né "Modalità test HTTP".
- Entra: *Assegnazione utente obbligatoria* sull'app aziendale con il solo gruppo dei tecnici;
  Accesso condizionale con MFA (e dispositivo conforme, se possibile).
- *Impostazioni → Portale*: reti per l'accesso locale ristrette alla LAN/VPN dei tecnici
  (es. `10.0.10.0/24`), non tutte le reti private; connessioni senza 365 **spente**.
- WAF: solo HTTPS, limite di richieste per IP, blocco geografico se possibile, e
  `/Admin`, `/Account/LocalLogin` e `/Setup` raggiungibili solo dagli IP interni (LAN o VPN). La regola
  deve ignorare maiuscole e minuscole e valere sul percorso **decodificato e normalizzato**, perché
  `/ADMIN`, `/%41dmin` e `/x/../Admin` aprono la stessa pagina:

  ```
  ^/(admin|setup|account/locallogin)(/|$)
  ```

  Verifica da un indirizzo esterno: ogni riga deve mostrare il codice di blocco del WAF (es. 403), mai 200 o 302.

  ```bash
  for p in /Admin /ADMIN/Settings /%41dmin/Settings /x/../Admin/Settings /x/%2e%2e/Admin/Settings /Setup /account/locallogin; do
    curl -s -o /dev/null -w "%{http_code} $p\n" --path-as-is "https://launcher.example.com$p"
  done
  ```
- Almeno due accessi di emergenza con MFA configurata.
- Credenziale Entra con **certificato** (niente segreto client) e utenti approvati uno per uno.

### Aggiornamento, backup, ripristino

Aggiornando il container si aggiorna anche il Launcher distribuito dal portale: i tecnici ricevono
la proposta di aggiornamento alla prossima apertura.

```bash
docker compose pull && docker compose up -d          # aggiornamento
docker run --rm -v launcher-data:/data -v $PWD:/backup busybox \
    tar czf /backup/launcher-data-$(date +%F).tgz -C /data .   # backup del volume
```

Per ripristinare servono **volume + chiave master**: senza la chiave i segreti salvati non si
leggono più (vanno reinseriti dalla sezione admin).

---

## 4. Configurazione iniziale del portale

1. Aprire `https://launcher.example.com/Setup` e inserire il token preso dai log, la propria
   email e una password robusta: si crea il primo **accesso di emergenza** (amministratore locale).
2. Al primo accesso locale si configura la verifica in due passaggi (Microsoft Authenticator) e si
   salvano i codici di recupero, ad esempio come password in Hudu.
3. **Amministrazione → Impostazioni**. Le sezioni con chiavi o regole di accesso, come gli *Accessi di
   emergenza* e l'approvazione degli utenti, sono in sola lettura finché non si **conferma l'identità**
   (credenziali Microsoft 365 o codice dell'app); la conferma vale 15 minuti.
   - *Microsoft 365*: tenant ID e client ID → **Salva**; poi **Genera certificato**, scaricare il
     `.cer`, caricarlo in Entra (*Certificates & secrets → Certificates*) e premere **Prova e
     attiva** (dettagli in [ENTRA.md](ENTRA.md#6-credenziale-del-portale-certificato)).
     La chiave privata resta cifrata nel portale e non si scarica. Il certificato dura 2 anni: un
     mese prima della scadenza la pagina di stato lo segnala; il rinnovo è lo stesso percorso e
     la credenziale attuale resta valida finché il nuovo certificato non è attivo.
     Consigliata anche l'attestazione `auth_time` ([ENTRA.md](ENTRA.md#5-manifest-e-token)).
   - *Hudu*: indirizzo `https://yourcompany.huducloud.com` e chiave → **Prova**. Cambiando
     l'indirizzo va riscritta la chiave; lo stesso vale per il token di RustDesk.
   - *RustDesk* (facoltativo): **Usa RustDesk come jump host**, indirizzo API, token, password di
     connessione → **Prova**. Per un client personalizzato (RustDesk Server Pro) si può indicare il
     percorso dell'eseguibile; il Launcher lo usa solo se il file esiste dentro Programmi. Con
     RustDesk spento il portale nasconde gateway e rubrica e apre solo connessioni dirette.
   - *Portale*: reti ammesse per l'accesso admin di emergenza (solo reti interne o VPN).
     L'opzione *connessioni senza Microsoft 365* lascia usare il Launcher agli admin entrati con
     utente locale: biglietto monouso valido solo dallo stesso IP del browser, registrato come
     "senza 365". Tenerla spenta in esercizio e accenderla solo per emergenze.
   - *Portale → Cache offline*: quanti asset un tecnico può preparare per l'uso senza internet
     (predefinito 10, 0 = funzione spenta) e per quanti minuti restano nel Launcher (predefinito 60).
     I tecnici selezionano gli asset con le caselle (anche un gruppo intero); la barra in basso
     offre **Offline** (grigio oltre il limite o se manca un IP), **Modifica in blocco** (gateway,
     credenziale se gli asset sono dello stesso cliente, protocollo, visibilità) e **Nascondi**.
   - *Desktop remoto*: predefiniti per tutte le connessioni RDP. Consigliati: solo appunti,
     tasti di Windows al computer remoto, desktop adattato alla scheda. Ogni asset (matita →
     *Opzioni Desktop remoto*) può cambiarli, ad esempio sessione /admin o WebAuthn.
   - *Terminale SSH e Telnet*: regole di colore `colore espressione`, una per riga.
   - *Credenziali personali* (spente di default): accenderle se alcuni apparati vanno usati con
     l'utente di ciascun tecnico invece che con una password di Hudu. Serve il **Launcher 1.6.0** o
     successivo: con un Launcher più vecchio la connessione parte senza credenziale e il portale
     lo avvisa. Si possono modificare i **nomi suggeriti** (uno per riga, es. *Domain Admin*,
     *Firewall*). I tecnici creano e salvano le loro credenziali dalla pagina **Credenziali** del
     portale: scelti il cliente e il tipo (dai nomi suggeriti) il nome si compila da solo, ad esempio
     "CLIENTE - Domain Admin", e si può correggere; con più clienti si scrive un nome comune che i
     colleghi ritrovano già proposto. Un tecnico vede le credenziali dei clienti del suo gruppo; se
     una vale anche per clienti che non vede, di quelli compare solo il numero, mai il nome. Chi
     vede tutti i clienti di una credenziale può rinominarla (il nome cambia per tutti). Password e codice OTP si scrivono nel
     Launcher e finiscono nel file `Documenti\Hudu Launcher\credenziali-personali.hlvault`, che
     contiene anche il backup delle impostazioni del Launcher (ripristinate su un PC nuovo alla
     prima sincronizzazione). **Amministrazione → Credenziali personali** mostra chi le ha salvate
     e dove sono usate, e permette di rinominarle, cambiare i clienti o eliminarle per tutti.
     Una credenziale che nessuno ha più salvato si toglie da sola dopo un giorno, anche dagli asset.
4. **Stato e sincronizzazione → Sincronizza ora**
5. **Layout Hudu**: abilitare i layout collegabili (es. Virtual Machines, Physical Server,
   Firewalls, Switches) e verificare i campi proposti. Per avere il gateway RustDesk letto da Hudu,
   indicare il campo *RustDesk ID* nel layout *VPN & Remote Access* (va prima aggiunto al layout).
   Gli indirizzi si prendono dall'**IPAM** di Hudu: l'IP va collegato all'asset (Related Items →
   IP Addresses) e il layout va abilitato. Nell'editor di un asset si sceglie solo tra gli IP
   dell'IPAM; se l'asset non ne ha, il portale lo segnala ("va caricato") e usa per ora il campo
   IP del layout; se ne ha più di uno, chiede di scegliere quello giusto (vale il campo IP del
   layout, se coincide con uno di questi). Si possono scegliere anche gli IP dell'IPAM dello stesso
   cliente collegati all'asset solo come elementi correlati (*Related Items*), per esempio l'IP
   pubblico della WAN assegnato al firewall ma usato per raggiungere un servizio pubblicato dal WAF:
   compaiono come "correlato in Hudu" e non sono mai l'indirizzo automatico. Dopo una modifica in Hudu, **Aggiorna da Hudu** nella
   pagina del cliente rilegge subito solo quel cliente (al massimo una volta al minuto).
   Le **credenziali** si scelgono solo tra le password collegate all'asset in Hudu: quella
   assegnata (creata dentro l'asset, ★) o quelle *related* nella barra di destra (↔), anche se
   condivise con altri asset. Con una sola password collegata, o una sola assegnata, si usa da
   sola; una scelta fatta prima e non più collegata viene segnalata ("va collegata in Hudu") e
   non si usa. Le **pagine web** usano l'**FQDN** che l'IPAM associa all'IP (es.
   `vcenter.cliente.local`, o `https://vcenter.cliente.local:9443/ui` con porta e percorso);
   nell'editor si può scegliere di usare l'IP. Senza FQDN nell'IPAM si usa l'IP.
   **Avvisi dei clienti**: i flag che in Hudu sono messi su un cliente (Hudu 2.40 o successivo) si
   leggono a ogni sincronizzazione e con **Aggiorna da Hudu**. In **Impostazioni → Avvisi dei
   clienti** si scelgono i tipi di flag (es. *Critical*) che chiedono conferma prima di collegarsi;
   gli altri compaiono solo come avviso. I tipi compaiono dopo la prima sincronizzazione.
6. **Accessi di emergenza**: crearne almeno un secondo (password robusta + app di autenticazione).
7. Entrare con **Accedi con Microsoft 365**: la richiesta finisce in attesa. Con l'accesso di
   emergenza approvarla in **Utenti → Approva… → Amministratore**; da quel momento l'accesso locale serve solo per
   le emergenze. I colleghi che entrano dopo si approvano allo stesso modo (il pulsante Admin mostra
   quante richieste sono in attesa).

---

## 5. App Windows (Hudu Launcher)

### Compilazione e distribuzione dal portale

La pipeline **Build** su GitHub compila il Launcher (installer, MSI per Intune, pacchetto e feed
degli aggiornamenti) e lo mette **dentro l'immagine Docker del portale**, con la stessa versione.
Per una versione ufficiale si crea un tag `vX.Y.Z`: la pipeline pubblica l'immagine `X.Y.Z` e
mette gli stessi file anche nelle **Release** del repository, con `SHA256SUMS.txt`.

Aggiornando il container si aggiorna anche il Launcher distribuito:

- **Download**: menu **Launcher** in alto nel portale. Un solo installer, l'**MSI per utente**: si
  installa con un doppio clic, senza diritti di amministratore, o con Intune. L'installer `.exe`
  equivalente resta solo nelle Release di GitHub.
- **Aggiornamenti**: all'apertura il Launcher controlla il portale e propone la nuova versione; se
  ci sono connessioni aperte la installa alla chiusura. Niente diritti di amministratore.
- **Senza portale** (Launcher usato solo con la connessione rapida e le connessioni locali): controlla
  l'ultima Release del repository da cui è stato compilato, con lo stesso feed firmato, e si aggiorna
  allo stesso modo, anche in silenzio quando è nascosto. Si spegne con il criterio `GitHubUpdates = 0`.
- **Controllo**: **Amministrazione → Launcher** mostra per ogni utente versione, PC e ultimo uso
  (li comunica il Launcher a ogni connessione) e permette di impostare una **versione minima**:
  i Launcher più vecchi non si collegano e propongono l'aggiornamento.

I Launcher fino alla 1.3.1 non si aggiornano da soli: la prima volta vanno installati a mano
(download dal portale o MSI con Intune), poi gli aggiornamenti sono automatici.

### Firma degli aggiornamenti (una volta)

Il Launcher installa solo aggiornamenti con il feed firmato dalla pipeline: anche chi
controllasse il portale non potrebbe distribuire un Launcher modificato. Si crea una coppia di
chiavi ECDSA P-256, con PowerShell 7 (`pwsh`):

```powershell
$k = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
$k.ExportPkcs8PrivateKeyPem() | Set-Content -NoNewline launcher-update-key.pem   # chiave privata
[Convert]::ToBase64String($k.ExportSubjectPublicKeyInfo())                       # chiave pubblica
```

oppure con OpenSSL:

```bash
openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out launcher-update-key.pem
openssl ec -in launcher-update-key.pem -pubout -outform DER | base64 -w0
```

Su GitHub, **Settings → Secrets and variables → Actions**:

| Tipo | Nome | Valore |
|---|---|---|
| Secret | `LAUNCHER_UPDATE_KEY` | contenuto di `launcher-update-key.pem` |
| Variable | `LAUNCHER_UPDATE_PUBLIC_KEY` | la riga base64 della chiave pubblica |

Conservare la chiave privata come password in Hudu e cancellare il file. Se la chiave cambia, i
Launcher già installati rifiutano i nuovi aggiornamenti e vanno reinstallati una volta. Senza
chiave la pipeline funziona lo stesso, ma senza aggiornamenti automatici (la pagina admin lo
segnala).

#### Seconda firma post-quantistica (ML-DSA, consigliata)

Accanto alla firma ECDSA la pipeline può aggiungere una firma **ML-DSA-65** (FIPS 204), che resta
sicura anche contro un futuro computer quantistico. I Launcher che hanno la chiave ML-DSA, su un
Windows che la sa verificare (Windows 11 24H2/25H2 aggiornati), accettano il feed solo con
**entrambe** le firme; sui Windows più vecchi verificano la sola ECDSA, come prima. Per i tecnici
non cambia nulla: gli aggiornamenti arrivano da soli.

Si crea una seconda coppia di chiavi con OpenSSL 3.5 o successivo:

```bash
openssl genpkey -algorithm ML-DSA-65 -out launcher-update-key-mldsa.pem
openssl pkey -in launcher-update-key-mldsa.pem -pubout -outform DER | base64 -w0
```

oppure, con l'SDK .NET 11 su Windows 11 24H2/25H2 aggiornato, dalla cartella `connector`:

```powershell
dotnet run tools/sign-feed-mldsa.cs -- nuova-chiave launcher-update-key-mldsa.pem
```

Su GitHub, sempre in **Settings → Secrets and variables → Actions**:

| Tipo | Nome | Valore |
|---|---|---|
| Secret | `LAUNCHER_UPDATE_KEY_MLDSA` | contenuto di `launcher-update-key-mldsa.pem` |
| Variable | `LAUNCHER_UPDATE_PUBLIC_KEY_MLDSA` | la riga base64 della chiave pubblica |

Come per l'altra chiave: conservarla in Hudu e cancellare il file. Le release (tag) senza il
segreto, se la variabile è impostata, si fermano con un errore. Dalla prima versione compilata con
la chiave i Launcher chiedono entrambe le firme; quelli precedenti continuano ad aggiornarsi con la
sola ECDSA. La pagina **Amministrazione → Launcher** mostra "Sì, ECDSA e ML-DSA".

L'indirizzo del portale si può inserire nell'app con la variabile **Settings → Secrets and
variables → Actions → Variables** `LAUNCHER_PORTAL_URL`. In un repository pubblico l'installer è
scaricabile da chiunque: meglio lasciarla vuota e impostare l'indirizzo con Intune (registro, vedi
sotto) o lasciarlo imparare dal primo link.

Se l'indirizzo non è impostato in nessuno dei due modi, il Launcher lo **chiede al primo link**
aperto dal portale ("Usare questo indirizzo come portale?") e lo ricorda; si cambia
dall'ingranaggio in basso a destra. All'avvio non compare nessuna schermata di configurazione.
Un link che arriva da un portale diverso da quello impostato viene rifiutato.

### Distribuzione con Intune

L'installazione è **per utente**, in `%LocalAppData%\HuduLauncher`, senza diritti
amministrativi. L'app registra da sola il protocollo `hudulauncher://` per l'utente.

Se l'installer viene avviato con un account diverso da quello collegato a Windows (per esempio
*Esegui come altro utente* con l'account amministrativo), il Launcher se ne accorge al primo avvio,
non si avvia e spiega di installarlo dall'account normale del tecnico (e come togliere la copia
finita nell'altro profilo).

**Modalità in background (predefinita).** Il Launcher parte all'accesso a Windows senza finestra
(voce *Run* dell'utente, nessun servizio di sistema né diritto amministrativo) e resta nell'area di
notifica. Da lì:

- poco dopo l'avvio carica e rilascia, senza mostrare finestre, i componenti lenti al primo uso
  (WebView2 del terminale e delle pagine web, controllo di Desktop remoto, SSH), così anche la prima
  scheda si apre subito;
- prepara subito l'accesso Microsoft 365 e lo rinnova ogni 20 minuti, così la prima connessione
  non aspetta il broker di Windows, nemmeno dopo ore di inattività. Senza rete il rinnovo non si
  tenta e riparte appena la rete torna; un rinnovo che non risponde si abbandona dopo 60 secondi,
  senza accumularsi;
- controlla gli aggiornamenti all'avvio e ogni 4 ore e, quando è nascosto e senza connessioni
  aperte, li installa in silenzio e riparte in background;
- chiudendo la finestra (X) il Launcher si nasconde e resta pronto; per uscire del tutto si usa
  **Esci** dal menu dell'icona.

Il tecnico può disattivarla dall'ingranaggio in basso a destra; l'amministratore può imporla o
toglierla con il valore `AutoStart` (sotto).

**Con l'MSI (consigliato).** Scaricare l'MSI da **Amministrazione → Launcher** (o dalle Release)
e caricarlo in **App → Windows → Aggiungi → App line-of-business**, assegnato al gruppo dei
tecnici. L'MSI è **per utente**, come l'installer: installa lo stesso Launcher nella stessa
cartella (`%LocalAppData%\HuduLauncher`), quindi exe e MSI non creano installazioni separate.
Intune lo installa nel contesto dell'utente. Le versioni successive arrivano dal portale: l'MSI
non va ripubblicato a ogni rilascio.

Se su un PC sono rimaste installazioni fatte con l'MSI della 1.4.1 (che andava in Program Files),
disinstallarle una volta da *Impostazioni → App*: impostazioni e dati del Launcher restano.

**Con l'installer come app Win32**, in alternativa:

1. Preparare il pacchetto: `IntuneWinAppUtil.exe -c <cartella> -s HuduLauncher-win-Setup.exe -o <output>`
2. **App → Windows → Aggiungi → App di Windows (Win32)**
   - Comando di installazione: `HuduLauncher-win-Setup.exe --silent`
   - Comando di disinstallazione: `"%LocalAppData%\HuduLauncher\Update.exe" --uninstall --silent`
   - Comportamento di installazione: **Utente**
   - Regola di rilevamento: file `%LocalAppData%\HuduLauncher\current\HuduLauncher.exe` esistente
   - Assegnazione: gruppo dei tecnici
3. Le nuove versioni le installa il Launcher dal portale; ripubblicare il pacchetto serve solo
   per le nuove installazioni con una versione più recente.

Il runtime WebView2 (terminale SSH/Telnet) è già presente in Windows 10 e 11.

### Impostazioni facoltative nel registro

Chiave `HKCU\Software\Policies\HuduLauncher` (o `HKLM\...` per tutto il PC):

| Valore | Tipo | Uso |
|---|---|---|
| `PortalUrl` | Stringa | Indirizzo del portale, se non inserito in compilazione |
| `RustDeskPath` | Stringa | Percorso del client RustDesk, se non è trovato da solo (link `rustdesk://` registrato, `C:\Program Files\RustDesk` o una cartella con "rustdesk" nel nome). Ha la precedenza sul percorso impostato nel portale |
| `WinboxPath` | Stringa | Percorso di `winbox.exe` per le connessioni MikroTik. Se manca, il Launcher lo chiede al tecnico alla prima connessione WinBox (e si cambia dalle impostazioni) |
| `TnsNamesPath` | Stringa | `tnsnames.ora` in cui il Launcher aggiunge le voci `HUDULAUNCHER_n` per le connessioni Oracle. Deve essere modificabile dall'utente (non dentro `C:\Program Files`). Se manca, si chiede alla prima connessione Oracle |
| `AutoStart` | Stringa | `1`: modalità in background sempre attiva (avvio all'accesso a Windows, accesso 365 e aggiornamenti preparati in anticipo); `0`: mai, il Launcher si apre solo dai link e si chiude con la finestra. Se manca, è attiva e il tecnico può spegnerla nelle impostazioni del Launcher |
| `GitHubUpdates` | Stringa | `0`: un Launcher senza portale non si aggiorna dalle Release di GitHub (per esempio se le versioni si distribuiscono con Intune). Se manca, si aggiorna dalle Release del repository da cui è stato compilato, solo con il feed firmato dalla pipeline. Con il portale non conta: gli aggiornamenti arrivano sempre dal portale |
| `QuickConnect` | Stringa | `0`: niente connessione rapida (indirizzo o porta seriale scritti dal tecnico, senza portale): le connessioni partono solo dal portale. Spegne anche le connessioni locali salvate. Se manca, è disponibile |
| `LocalPasswords` | Stringa | `0`: nelle connessioni locali salvate le password e le chiavi SSH non si possono ricordare (si chiedono a ogni connessione; per le chiavi resta l'agent SSH) né esportare o importare; quelle salvate prima del criterio restano nel file ma non si usano. Se manca, il tecnico può salvarle, cifrate con DPAPI per il suo utente di Windows o con la chiave del portale |
| `SshAgentPipe` | Stringa | Nome della named pipe dell'agent SSH per l'accesso con chiave (lettere, cifre, `-`, `_`, `.`). Se manca, `openssh-ssh-agent`: quella del servizio "OpenSSH Authentication Agent" di Windows, usata anche da 1Password, Bitwarden e KeePassXC |
| `LocalPasswordsPortal` | Stringa | `1`: le password delle connessioni locali si salvano cifrate con la chiave del portale (valgono su tutti i PC dell'utente; servono il portale in https, l'accesso Microsoft 365 e le credenziali personali attive); `0`: sempre con Windows (DPAPI). Con `1` e il portale non configurato non si salva niente. Se manca, sceglie il tecnico nelle Impostazioni (predefinito: Windows) |

### Niente richiesta "Aprire hudulauncher?" nel browser

Intune → **Catalogo impostazioni → Microsoft Edge** (e Google Chrome se usato) → *Define a list of
protocols that can launch an external application from listed origins without prompting the user*:

```json
[{"protocol": "hudulauncher", "allowed_origins": ["https://launcher.example.com"]}]
```

---

## 6. Prima prova sul campo

1. Accedere al portale con 365, aprire un cliente con gateway impostato, premere **RDP** su un server.
2. Il browser apre il Launcher: passi *Accesso 365 → Richiesta al portale → Tunnel RustDesk → Connessione*.
3. La scheda RDP entra con le credenziali di Hudu. La finestra "Port Forward" di RustDesk viene
   ridotta a icona e chiusa quando si chiude l'ultima scheda. Se il server rifiuta utente o
   password (con NLA), al posto della finestra di Windows la scheda spiega il motivo (password
   sbagliata, account bloccato, password scaduta…) e propone: correggere la password della
   credenziale personale e riprovare, usare un'altra credenziale personale salvata (solo per
   quella scheda) o scrivere utente e password a mano. Una password di Hudu vecchia si corregge
   in Hudu.
4. Se qualcosa non va: pulsante **registri** in basso a destra nel Launcher
   (`%LocalAppData%\HuduLauncherData\logs`) e **Amministrazione → Registro accessi** nel portale.

## 7. Limiti noti

| Limite | Effetto | Soluzione definitiva |
|---|---|---|
| RustDesk non accetta da riga di comando porta e destinazione del tunnel | Il Launcher scrive la regola nel file del dispositivo e apre `--port-forward` | Richiesta a RustDesk: inoltrare `--port-forward <ID> <porta> <host> <porta>` dall'interfaccia al motore (già supportato dal motore) |
| Se un tunnel verso lo stesso gateway è già aperto, RustDesk non rilegge il file | Il Launcher riapre i tunnel: le sessioni RDP si riconnettono da sole, quelle SSH vanno riaperte | Come sopra |
| La password di RustDesk passa come argomento a RustDesk | Visibile per un istante ai processi dello stesso utente | Usare la password della rubrica condivisa anche da riga di comando (richiesta a RustDesk) |
| Primo collegamento a un dispositivo mai usato da quel PC | RustDesk potrebbe non trovare il file del dispositivo | Collegarsi una volta dalla rubrica di RustDesk |
| Certificato RDP non verificabile (ci si collega a 127.0.0.1) | Nessun avviso del certificato | Canale già cifrato end-to-end da RustDesk |
