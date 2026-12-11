# Deploy con Docker Compose

Guida per mettere in piedi il management server Dupli (API + web UI) su una singola macchina Linux con Docker, usando lo stack in `deploy/docker-compose.yml`: server, PostgreSQL e Caddy (TLS automatico via Let's Encrypt).

Adatta a un homelab, una VM singola o un piccolo deployment self-hosted. Per un deployment gestito su Azure Container Apps, vedi [`deploy-azure-container-apps.md`](deploy-azure-container-apps.md).

## Architettura

```
Browser operatori ──HTTPS──┐
                            ▼
Agent Windows/Linux ─HTTPS─► Caddy (443/80, TLS automatico) ──► server (porta 8080, rete interna)
                                                                    │
                                                                    ▼
                                                          PostgreSQL (volume dedicato)

Server/Agent ────────HTTPS──► S3 (Wasabi / Backblaze B2 / AWS / RustFS-MinIO): 1 repository restic per VM
```

Tutto lo stato persistente vive in tre volumi Docker: `pgdata` (database), `dupli-keys` (key ring di Data Protection, cifra le password dei repository e le chiavi S3 in escrow: **senza di esso i segreti nel database non sono più decifrabili**) e `dupli-tools` (cache dei binari restic).

## Prerequisiti

- Una macchina Linux con Docker Engine e il plugin `docker compose`.
- Un dominio (`DUPLI_HOST`) che punti all'IP della macchina, con le porte 80/443 raggiungibili da Internet: Caddy le usa per ottenere il certificato TLS via ACME. Per test locali puoi usare `localhost` (Caddy userà la sua CA locale, non fidata dai client fino a quando non ne importi il certificato).
- Per il login degli operatori non serve nulla di esterno: la modalità predefinita (`Local`, email e password) crea il primo Owner da un setup wizard. In alternativa, con `DUPLI_AUTH_MODE=EntraId`, un'app registration Microsoft Entra ID (piattaforma "Web", redirect URI `https://<DUPLI_HOST>/signin-oidc`, logout URL `https://<DUPLI_HOST>/signout-callback-oidc`, un client secret).
- Un bucket S3-compatibile (Wasabi, Backblaze B2, AWS S3, RustFS/MinIO...) dove gli agent scriveranno i repository restic — non serve configurarlo ora, si fa dalla web UI per singola VM.

## Passi

1. Clona il repository sulla macchina che ospiterà il server (o copia solo `deploy/` e il codice sorgente, necessario perché l'immagine del server viene buildata localmente da `Dockerfile`).

2. Copia e compila il file d'ambiente:

   ```bash
   cp deploy/.env.example deploy/.env
   ```

   Apri `deploy/.env` e imposta almeno:
   - `DUPLI_HOST`: il dominio pubblico (es. `backup.example.com`).
   - `POSTGRES_PASSWORD`: password del database.
   - Solo con `DUPLI_AUTH_MODE=EntraId` (in `Local`, il default, sono ignorate): `ENTRA_TENANT_ID`, `ENTRA_CLIENT_ID`, `ENTRA_CLIENT_SECRET` dall'app registration e `DUPLI_BOOTSTRAP_OWNER_EMAIL`, la tua email (o UPN): è l'unico account accettato al primo avvio, finché non esiste nessun utente operatore, e diventa il primo Owner.
   - `DUPLI_ADMIN_API_KEY` (consigliato): abilita la pagina di recupero `/admin` (break-glass), utile se perdi password o authenticator.
   - Un canale per le e-mail di alert (`NOTIFICATIONS_CHANNEL=Smtp` con `SMTP_*`, oppure `Office365` con `O365_*`). Vedi i commenti in `deploy/.env.example` per i dettagli di ciascun canale.

3. Avvia lo stack (build incluso):

   ```bash
   docker compose -f deploy/docker-compose.yml --env-file deploy/.env up -d --build
   ```

   Caddy ottiene il certificato TLS al primo avvio (può richiedere qualche decina di secondi per un dominio pubblico). Segui i log con:

   ```bash
   docker compose -f deploy/docker-compose.yml logs -f
   ```

4. Apri `https://<DUPLI_HOST>`. In `Local` compare il setup wizard: scegli email e password del primo Owner (il wizard è aperto solo finché non esiste nessun utente, quindi fallo subito dopo l'avvio). In `EntraId` accedi con l'email impostata in `DUPLI_BOOTSTRAP_OWNER_EMAIL`; finché la tabella utenti è vuota può accedere solo il bootstrap owner. Da **Users** puoi invitare gli altri operatori (ruoli Owner/Operator/Viewer).

5. Installa il primo agent su una VM Windows (o, per test, sul container Linux di `deploy/agent/`) seguendo il flusso di enrollment dalla pagina **Agents** della web UI (token una tantum + comando `dupli-agent install`).

## Uso domestico / Local mode

Per un NAS, un Raspberry o un server in LAN, Dupli non ha bisogno di Azure né di Microsoft Entra ID: con `DUPLI_AUTH_MODE=Local` (il default dello stack) gli operatori entrano con email e password.

Percorso rapido, con un `.env` minimo:

```bash
DUPLI_HOST=localhost          # oppure il nome in LAN, es. dupli.lan
POSTGRES_PASSWORD=<una password>
DUPLI_ADMIN_API_KEY=<una chiave lunga e casuale>   # consigliata, vedi "Recupero accesso"
DUPLI_AGENT_SIGNING_KEY=<openssl rand -base64 32>  # consigliata: token agent stabili tra i riavvii
```

1. Avvia lo stack (passo 3 sopra) e apri `https://<DUPLI_HOST>`: il **setup wizard** crea il primo Owner. Il wizard esiste solo a tabella utenti vuota e si chiude appena usato; sul server si legge nei log l'avviso "setup wizard is open" finché è aperto.
2. Da **Users** inviti gli altri: l'invito produce un **link di attivazione** monouso (valido 7 giorni) con cui la persona sceglie la password. Il link è copiabile dalla pagina e viene anche inviato per email se è configurato un canale (`SMTP_*` o `O365_*`). Senza canale di posta, copi il link e lo consegni tu.
3. Ognuno può attivare, dal menu utente, l'autenticazione a due fattori con qualsiasi app TOTP (Google/Microsoft Authenticator, Aegis, 1Password...): vengono mostrati una sola volta 10 codici di recupero monouso.

Regole di sicurezza (NIST 800-63B):
- la password ha da 10 a 128 caratteri, senza regole di composizione né scadenza;
- dopo 10 tentativi falliti consecutivi (password o codice TOTP) l'account è bloccato per 15 minuti; la risposta è identica a quella delle credenziali errate e il blocco è registrato nei log. Soglia e durata sono configurabili con `Dupli__Auth__Local__MaxFailedAttempts` e `Dupli__Auth__Local__LockoutDuration`; durata dei link con `ActivationTokenLifetime` (7 giorni) e `ResetTokenLifetime` (1 ora);
- gli endpoint di accesso hanno un rate limit per IP (`Dupli__RateLimiting__*`);
- cambio o reset della password, disattivazione di un utente e azzeramento del TOTP chiudono le sessioni aperte di quella persona (entro pochi secondi).

Password dimenticata:
- **Self-service**: la pagina di login offre "Password dimenticata?" solo se è configurato un canale di posta; invia un link valido 1 ora e risponde sempre allo stesso modo, che l'indirizzo esista o no. Il reset via email non disattiva il TOTP.
- **Owner**: dalla pagina **Users** un Owner copia (e invia) un nuovo link di attivazione o di reset, e può azzerare il TOTP di chi ha perso authenticator e codici di recupero.
- **Break-glass**: con `DUPLI_ADMIN_API_KEY` impostata, la pagina `/admin` apre una sessione di 15 minuti limitata alla gestione utenti, anche se nessun Owner riesce più a entrare.

Il link di attivazione usa `Dupli__Auth__Local__PublicBaseUrl`, che lo stack imposta a `https://<DUPLI_HOST>`. Se la variabile è vuota si usano schema e host della richiesta, che un chiamante anonimo controlla (header `Host`): lasciala sempre impostata quando il server è raggiungibile da reti non fidate.

### Cambiare modalità su un'istanza esistente

Il passaggio tra `EntraId` e `Local` (in entrambe le direzioni) non migra dati: un utente è "attivo" a seconda della modalità (con Entra ID ha l'`object_id`, in Local ha una password), gli altri risultano "invitati". Passando da Entra ID a Local nessuno ha ancora una password, quindi **imposta prima `DUPLI_ADMIN_API_KEY`**: dalla pagina `/admin` (break-glass) generi il link di attivazione per il tuo utente (o per uno nuovo) e riprendi il controllo. Le sessioni aperte nella modalità precedente non valgono più.

### HTTPS per un nome di LAN

Il login funziona anche su HTTP (i cookie accettano la richiesta così com'è), ma una password in chiaro in LAN è evitabile: con `DUPLI_HOST=dupli.lan` Caddy non può ottenere un certificato pubblico. Puoi usare la sua CA interna, aggiungendo `tls internal` al blocco del sito in `deploy/Caddyfile`:

```
{$DUPLI_HOST} {
	tls internal
	encode gzip
	reverse_proxy server:8080
}
```

e importare il certificato radice di Caddy (dal volume `caddy-data`, `pki/authorities/local/root.crt`) nei dispositivi che usano la console. Lo stesso nome deve essere raggiungibile dagli agent (DNS locale o `hosts`) e il loro sistema deve fidarsi della CA.

## Aggiornamenti

```bash
git pull
docker compose -f deploy/docker-compose.yml --env-file deploy/.env up -d --build
```

Il rebuild ricrea solo il container `server` (rolling restart, ~pochi secondi di downtime); `postgres` e i volumi restano intatti. Le migrazioni del database (DbUp) vengono applicate automaticamente all'avvio del server.

## Backup dello stack stesso

Lo stack non fa backup di se stesso: pianifica separatamente un backup di

- il database PostgreSQL (`pg_dump` dal container `postgres`, o uno snapshot del volume `pgdata`);
- il volume `dupli-keys` (**critico**: senza questo, le password dei repository restic e le chiavi S3 escrowate nel database sono permanentemente illeggibili anche se il database è integro);
- `deploy/.env` (contiene segreti, non è nel volume Docker).

## Ambiente di sviluppo locale

Per provare Dupli senza esporlo pubblicamente, aggiungi il profilo `dev` (avvia anche `mailpit` come catcher SMTP su `http://localhost:8025`, senza inviare mail reali):

```bash
docker compose -f deploy/docker-compose.yml --env-file deploy/.env --profile dev up -d --build
```

Con `DUPLI_HOST=localhost`, `NOTIFICATIONS_CHANNEL=Smtp`, `SMTP_HOST=mailpit`, `SMTP_PORT=1025`, `SMTP_SECURITY=None`. Per un ambiente di sviluppo end-to-end più completo (con agent Linux già enrollato, senza Docker Compose manuale), vedi la sezione "Local test stack (Aspire)" nel README principale.
