# Guida di studio: Chat Socket (TPSIT, socket TCP)

Materiale per prepararsi all'interrogazione. Si legge in quest'ordine:

> Spiegazione riga per riga del codice: [`CSHARP.md`](CSHARP.md) (server) e [`PYTHON.md`](PYTHON.md) (client).

1. [Mappa del progetto](#1-mappa-del-progetto): chi fa cosa e come viaggia un messaggio
2. [Il protocollo](#2-il-protocollo): tutti i `type`, i campi, le risposte
3. [Cosa è stato modificato](#3-cosa-è-stato-modificato-commit-per-commit): ogni modifica, con il perché
4. [Ricettario](#4-ricettario-modifiche-rapide-durante-linterrogazione): come rifare una modifica in 5-15 minuti
5. [Domande e risposte](#5-domande-e-risposte-di-teoria): teoria collegata al codice
6. [Limiti noti](#6-limiti-noti-del-progetto): cosa non è perfetto, e come ammetterlo
7. [Strategia per i 30 minuti](#7-strategia-per-i-30-minuti)

> I numeri di riga cambiano a ogni modifica: nel codice cerca il **nome del metodo** (es. `RiceviMessaggio`).

---

## 1. Mappa del progetto

```
 Browser ──HTTP POST──▶ Flask (client/main.py) ──TCP──▶ Server C# (backend/Program.cs)
    ▲                        │  ▲                              │
    └──── SSE (/stream) ◀────┘  └──── thread _receive ◀────────┘
```

| Parte | File | Cosa fa |
|---|---|---|
| Server | `backend/Program.cs` | `Accept` in ciclo, un **thread per client** (`ClientManager.DoClient`). Stato condiviso (`chats`, `clients`) protetto da `lockStato`. Salva le chat in `chats.json`. |
| Modifiche al server | `backend/Comandi.cs` | `partial class` con i comandi nuovi, i limiti, gli avvisi e i campi nuovi. In `Program.cs` restano solo le righe che li richiamano (commento `// modifica: vedi Comandi.cs`). |
| Client "ponte" | `client/main.py` | Flask. Apre **una** socket TCP verso il server (`SocketCommunication`) e un thread che legge dalla socket e mette i messaggi in una `Queue`. |
| Interfaccia | `client/static/index.js`, `templates/index.html` | Manda i comandi con `fetch` POST, riceve le risposte dal server con `EventSource` (SSE). |
| Client da terminale | `client/console_client.py` | Solo `socket` + `threading`, senza Flask. Utile per capire il protocollo. |
| Prove | `tests/test_server.py` | Prova il server con socket vere (framing, limiti, comandi). |

### Il viaggio di un messaggio di chat

1. L'utente scrive e preme invio: `inviaMessaggio()` fa `POST /api/message`.
2. Flask: `readJson` controlla `type` e i campi, `inoltra` chiama `SocketCommunication.send`: `json.dumps(payload)` + `\n\n\n`, spedito con `sendall`.
3. Server C#, thread di quel client: `RiceviMessaggio` legge dalla socket fino al terminatore, `Deserialize<Messaggio>`, `Gestisci` fa lo `switch` sul `type`, `Messaggi` aggiunge il testo alla chat e salva `chats.json`.
4. `Messaggi` costruisce la `Risposta` e la manda a **tutti i client che hanno quella chat aperta** (`InviaA`), mittente compreso. Nessuna risposta "diretta" al mittente: vede il proprio messaggio come tutti gli altri.
5. In Flask il thread `_receive` legge, taglia sul terminatore e fa `queue.put(testo)`.
6. `/stream` fa `queue.get()` e scrive `data: {...}` in SSE. Il browser riceve l'evento e chiama `gestisciMessaggio`.

La risposta **non** torna dalla `fetch`: la `fetch` risponde solo `{"status":"ok"}` (messaggio inoltrato). Tutto il resto arriva dallo stream. È il motivo per cui ci sono una `Queue` e un thread.

---

## 2. Il protocollo

Ogni messaggio è un **oggetto JSON seguito da `\n\n\n`** (`Terminatore` in C#, `TERMINATORE` in Python).

### Client → server

| `type` | Campi | Effetto |
|---|---|---|
| `connessione` | `sender` | Login. Il nome deve essere unico fra i connessi. Risposta: `connessione` con la lista delle chat. |
| `crea` | `name`, `is_private` | Crea una chat; chi la crea è il primo membro. Risposta a **tutti**: `crea`. |
| `messaggi` | `name` | **Senza** `content_message`: apre la chat, risposta con lo storico. |
| `messaggi` | `name`, `content_message` | Con testo: invia il messaggio ai client che hanno la chat aperta. |
| `utenti` | – | Risposta: `utenti` con `users`. |
| `privato` | `dest`, `content_message` | Messaggio diretto a un solo client, fuori da ogni chat. |
| `esci` | – | Lascia la chat aperta. |
| `chiusura` | – | Il server risponde `chiusura` e chiude la connessione. |

### Server → client

| `type` | Campi | Quando |
|---|---|---|
| `connessione` | `chats` | Login riuscito |
| `crea` | `name`, `chats` | Una chat è stata creata (a tutti) |
| `messaggi` | `name`, `messages` | Storico, alla apertura della chat |
| `messaggi` | `name`, `sender`, `content_message`, `timestamp` | Nuovo messaggio nella chat aperta |
| `utenti` | `users` | Risposta a `utenti` |
| `privato` | `sender`, `content_message` (+ `name` = destinatario nella conferma al mittente) | Messaggio privato |
| `info` | `content_message` | "X è entrato" / "X è uscito" |
| `esci` | `name` | Conferma di uscita |
| `errore` | `content_message` | Qualsiasi errore, la connessione resta aperta (tranne se il messaggio è troppo grande) |
| `chiusura` | – | Risposta a `chiusura` |

Regole: prima di tutto serve `connessione` (altrimenti errore). Chat pubblica: max 5 client. Chat privata: max 2 (il primo che apre dopo il creatore diventa il secondo).

---

## 3. Cosa è stato modificato (commit per commit)

Branch `ccr-ce9b1619-fdzpw5`. Le funzioni nuove stanno in **`backend/Comandi.cs`** (una `partial class`, il compilatore la unisce a `Program.cs`); in `Program.cs` ci sono solo piccole righe di aggancio, segnate con `// modifica: vedi Comandi.cs`, e le correzioni del bug. Per vedere cosa è cambiato nel file originale: `git diff a5f7222 -- backend/Program.cs`. **Il codice C# non è stato compilato né provato dall'assistente** (nell'ambiente di lavoro non c'era `dotnet`): prima di studiarlo, compila e lancia `python tests/test_server.py` (vedi [sezione 8](#8-come-provare)).

### Commit 1: bug nelle chat pubbliche

**Problema.** In `ControllaAccesso` (ramo pubblico) il codice faceva prima `members.Count >= MaxPubblica` e poi `members.Add(sender)` **senza** controllare se il client fosse già dentro. Quindi:
- il creatore è già in `members` e, aprendo la chat, si aggiungeva una seconda volta;
- un client che riapre la chat si aggiunge ogni volta: dopo 5 aperture la chat è "piena" anche se dentro c'è una persona sola;
- un client già dentro non poteva riaprire una chat piena.

Inoltre `Chiudi()` non toglieva il client da `members`, e `members` viene scritto in `chats.json`: dopo un riavvio le chat pubbliche risultavano ancora piene.

**Correzione.**
```csharp
if (chat.members.Contains(sender)) return null;   // prima del controllo Count
```
In `Chiudi()` il client viene tolto da `members` di tutte le chat pubbliche; in `CaricaChat()` le chat pubbliche partono vuote (all'avvio non c'è nessuno connesso).

**Da saper dire:** "`members` nelle chat pubbliche significa *chi è presente adesso*, nelle private *chi ha il diritto di entrare* (per questo restano salvati)".

### Commit 2: comandi `utenti`, `privato`, `esci`

Metodi in `Comandi.cs`, `case` nello `switch` di `Gestisci` in `Program.cs`. Tutti seguono la stessa ricetta: `case` in `Gestisci` → metodo → risposta (vedi [4.1](#41-aggiungere-un-nuovo-comando-in-3-punti)).

- `Utenti()`: copia i nomi di `clients` **dentro il lock**, poi invia fuori dal lock.
- `Privato()`: cerca il destinatario in `clients` dentro il lock, invia **fuori** dal lock. Errori: campi mancanti, utente non connesso, messaggio a se stessi. Il mittente riceve la conferma (`name` = destinatario).
- `EsciDallaChat()`: azzera `chatAperta`; se la chat è pubblica libera anche il posto. Errore se non c'è nessuna chat aperta.
- Nuovi campi: `dest` in `Messaggio`, `users` in `Risposta`.

### Commit 3: avvisi di ingresso/uscita e timestamp

- `AvvisaIngresso` / `AvvisaUscita` (in `Comandi.cs`): `type: "info"` a **tutti gli altri** quando qualcuno entra (`InviaAgliAltri(risposta, escluso)`, che salta il client appena entrato) e a tutti quando esce (in `Chiudi`, dopo aver tolto il client da `clients`, e solo se era davvero connesso).
- Ingresso annunciato solo la **prima volta** (`bool nuovo`): se un client rimanda `connessione` non deve riannunciarsi.
- Timestamp `HH:mm:ss` salvato con il messaggio. Il campo è `string?` così i messaggi vecchi di `chats.json` (senza timestamp) continuano a caricarsi.
- La Flask non cambia: inoltra il testo così com'è.

### Commit 4: limiti e timeout

Le costanti stanno in `Comandi.cs`.

| Costante | Valore | A cosa serve |
|---|---|---|
| `MaxContenuto` | 500 caratteri | Testo di un messaggio di chat o privato |
| `MaxMessaggioBytes` | 64 KB | Se `data` supera 64 KB **senza** terminatore, errore e chiusura: senza questo limite un client potrebbe far crescere `data` (concatenazione di stringhe) fino a esaurire la memoria |
| `TimeoutInattivita` | 10 minuti | `ReceiveTimeout`: se il client non manda nulla, `Receive` lancia `SocketException` (TimedOut), già gestita in `DoClient` → `Chiudi()` |

> Attenzione: con il timeout, un utente del sito web inattivo per 10 minuti viene disconnesso (il browser mostra "chiuso"). È una scelta, si cambia in una riga.

### Altri file

- `client/console_client.py`: client da terminale (socket + thread). I comandi sono nell'intestazione del file.
- `tests/test_server.py`: 10 prove contro un server acceso (framing TCP, chat piena, bug corretti, limiti).
- `docs/CSHARP.md` e `docs/PYTHON.md`: spiegazione dettagliata del server e del client, riga per riga.
- `.gitignore`: aggiunto `__pycache__/`.

**Non modificati:** `main.py`, `index.js`. L'interfaccia web ignora i nuovi `type` (finiscono nel `default` con `console.warn`) e non ha route per `utenti`/`privato`/`esci`; per aggiungerle vedi [4.1](#41-aggiungere-un-nuovo-comando-in-3-punti).

---

## 4. Ricettario: modifiche rapide durante l'interrogazione

### 4.1 Aggiungere un nuovo comando in 3 punti

Esempio: `utenti`.

**C# (`Program.cs`)**: in `Gestisci` un `case`, poi il metodo (nel progetto i metodi nuovi stanno in `Comandi.cs`; all'interrogazione puoi scriverlo direttamente in `Program.cs`):
```csharp
case "utenti":
    Utenti();
    return true;

private void Utenti() {
    List<string> nomi;
    lock (lockStato) { nomi = clients.Select(c => c.sender).ToList(); }
    Invia(new Risposta { type = "utenti", users = nomi });
}
// in class Risposta:  public List<string>? users { get; set; }
// se il comando ha campi nuovi, aggiungili anche in class Messaggio (es. dest)
```

**Flask (`main.py`)**: una route (copia quelle esistenti):
```python
@app.route("/api/users", methods=["POST"])
def users():
    dati, errore = readJson("utenti")
    if errore:
        return errore
    return inoltra({"type": "utenti"})
```

**JavaScript (`index.js`)**: una funzione e un `case` in `gestisciMessaggio`:
```javascript
function chiediUtenti() { return inviaJson("/api/users", { type: "utenti" }); }

case "utenti":
    aggiungiMessaggio("utenti", msg.users.join(", "));
    break;
case "info":
    aggiungiMessaggio("•", msg.content_message);
    break;
```

Regola d'oro: **dentro il `lock` si legge/modifica lo stato, fuori dal `lock` si manda sulla rete.**

### 4.2 Tabella delle modifiche tipiche

| Richiesta | Dove / come |
|---|---|
| Cambiare porta | `IPEndPoint(ipAddress, 5000)` in `StartListening`; client: `IP_ADDRESS_PORT` nel `.env` (default 5000 in `main.py`) |
| Server su un altro PC | Il server ascolta già su `IPAddress.Any`; il client usa `IP_ADDRESS=<ip del server>` nel `.env`. Controllare firewall |
| Solo localhost | `IPAddress.Loopback` al posto di `IPAddress.Any` |
| Cambiare terminatore | `Terminatore` (C#) **e** `TERMINATORE` (Python) uguali. `"\n"` basta: JSON non contiene a-capo grezzi (sono `\n` escapati) |
| Cambiare i limiti utenti | `MaxPubblica`, `MaxPrivata` |
| Cambiare backlog | `listener.Listen(10)` |
| Cambiare buffer | `new byte[1024]` e `new char[1024]` (C#); `recv(2048)` (Python). La dimensione del buffer **non** cambia il protocollo |
| Stampare IP del client | `((IPEndPoint)handler.RemoteEndPoint!).Address` dopo `Accept()` |
| Log di ogni messaggio | già c'è `Console.WriteLine("Protocollo di messaggio: ...")` in `DoClient`; aggiungi `sender` e ora |
| Limite di client totali | in `StartListening`, dopo `Accept`: se `clients.Count >= N` manda un errore e `handler.Close()` (leggere `clients.Count` dentro il lock) |
| Cambiare nome utente (`/nick`) | `case "nick"`: dentro il lock stesso controllo di `Connessione` (`clients.Any(c => c.sender == nuovo)`), poi `sender = nuovo` |
| Cancellare una chat | `case "elimina"`: nel lock `chats.Remove(chat)`, `SalvaChat()`, poi `InviaATutti` con la nuova lista (`ShowListChat()`); permetterlo solo a `chat.members[0]` (il creatore) |
| Messaggio a tutti (broadcast) | `InviaATutti(new Risposta { type = "info", content_message = ... })` |
| Cambiare formato timestamp | `DateTime.Now.ToString("HH:mm:ss")` in `Messaggi` |
| Messaggi solo da utenti nella chat | già così: `chatAperta != chat` → "Prima bisogna aprire la chat" |
| Protocollo a lunghezza prefissata | Vedi risposta 5.7: prefisso di 4 byte con la lunghezza; `Receive` finché non hai 4 byte, poi finché non hai `n` byte. In C#: `BitConverter` + `IPAddress.HostToNetworkOrder`; in Python `struct.pack("!I", n)` |
| Uscire con `Ctrl+C` in modo pulito | lato Python `try/finally` con `conn.chiudi()` (c'è in `console_client.py`) |

### 4.3 Debug: se qualcosa non funziona

- Il server stampa ogni messaggio ricevuto (`Protocollo di messaggio:`): guarda **cosa arriva davvero**.
- Il client non vede risposte? Controlla che ci sia il terminatore: senza, il server aspetta all'infinito.
- `Nome già in uso`: il vecchio client è ancora connesso (nome dentro `clients`).
- Prova sempre con `console_client.py`: se funziona lì e non sul sito, il problema è in Flask/JS, non nel server.

---

## 5. Domande e risposte di teoria

### 5.1 Socket e TCP

**Che cos'è una socket?** Un estremo di comunicazione identificato da indirizzo IP, porta e protocollo di trasporto. Il programma legge/scrive sulla socket come su un file; il sistema operativo gestisce rete e protocollo.

**TCP o UDP? Perché TCP qui?** TCP: orientato alla connessione, affidabile, ordinato, controllo di flusso e congestione, comunicazione a **flusso di byte**. UDP: datagrammi, nessuna garanzia, più leggero. Per una chat servono consegna e ordine dei messaggi, quindi TCP. Nel codice: `SocketType.Stream, ProtocolType.Tcp`.

**Cosa fanno `Bind`, `Listen`, `Accept`?**
- `Bind`: associa la socket all'indirizzo locale e alla porta (qui `IPAddress.Any:5000`, cioè tutte le interfacce).
- `Listen(10)`: passa in ascolto; 10 è il **backlog**, la lunghezza della coda delle connessioni già completate (handshake fatto) e non ancora prese da `Accept`.
- `Accept`: bloccante, restituisce una **nuova socket** dedicata a quel client. La `listener` continua ad ascoltare: ecco perché si creano un thread e un `ClientManager` per ogni socket restituita.

**Che differenza c'è fra `IPAddress.Any` e `127.0.0.1`?** `Any` (0.0.0.0) = tutte le interfacce, raggiungibile da altri PC. `Loopback` (127.0.0.1) = solo la macchina stessa.

**Cos'è l'handshake a tre vie?** `SYN` → `SYN-ACK` → `ACK`. Avviene dentro `connect` (client) / prima di `Accept` (server). La chiusura usa `FIN`/`ACK` (4 segmenti, ciascun verso si chiude per conto suo).

**Il client ha una porta?** Sì: il sistema operativo assegna una porta **effimera** (49152–65535 secondo IANA). La connessione è identificata dalla quaterna IP/porta client + IP/porta server. Porte: 0–1023 well-known, 1024–49151 registrate, il resto effimere. Il server qui usa 5000, Flask usa 8000 (devono essere diverse).

**Cosa succede se la porta è già occupata?** `Bind` lancia `SocketException` (`AddressAlreadyInUse`), catturata dal `catch` di `StartListening`.

### 5.2 Stream e framing (la domanda più probabile)

**TCP mantiene i confini dei messaggi?** **No.** È un flusso di byte: una `Send` da 100 byte può arrivare con due `Receive` (60+40), e due `Send` possono arrivare in una sola `Receive`. Per questo serve un **protocollo di framing**: il livello applicativo deve capire dove finisce un messaggio.

**Come lo risolve questo progetto?** Con un **delimitatore** (`\n\n\n`). `RiceviMessaggio` accumula i byte letti in `data`, cerca il terminatore con `IndexOf`, estrae il messaggio e **lascia in `data` quello che avanza** (può essere l'inizio del messaggio successivo, o anche uno intero). In Python lo stesso con `buffer.split(TERMINATORE, 1)` in un `while`.

**Altri metodi?** (1) Lunghezza fissa. (2) **Lunghezza prefissata**: i primi 4 byte dicono quanti byte seguono; si legge finché non si hanno tutti. Più robusto del delimitatore (il payload può contenere qualsiasi byte), ma serve l'ordine dei byte di rete (big endian). (3) Delimitatore, come qui. HTTP usa un misto (righe, `\r\n\r\n`, `Content-Length`).

**Il testo di un messaggio può contenere `\n\n\n`?** No, perché è dentro un JSON: Python (`json.dumps`) e C# (`JsonSerializer`) sostituiscono gli a-capo con la sequenza `\n` (due caratteri). Nel flusso non compare mai un vero `\n\n\n` dentro il messaggio, quindi il delimitatore è sicuro. Un protocollo binario non avrebbe questa garanzia.

**A cosa serve la classe `Decoder`?** Un carattere UTF-8 può occupare 1–4 byte. Se una `Receive` termina a metà di un carattere (es. una "è" spezzata), `Encoding.GetString` restituirebbe un carattere errato. Il `Decoder` è **stateful**: tiene i byte incompleti e li completa alla chiamata dopo. Per questo non si fa `GetString` su ogni singola `Receive`.

**`Receive` restituisce 0: cosa vuol dire?** L'altro lato ha chiuso la connessione in modo ordinato (ha mandato `FIN`). Nel codice: `if (bytesRec == 0) return null;` → `DoClient` esce dal ciclo → `Chiudi()`. In Python `recv` restituisce `b""`.

**E se il client cade senza chiudere (cavo staccato, crash)?** Non arriva nessun `FIN`: il server non se ne accorge finché non prova a scrivere (errore) o scade `ReceiveTimeout` (aggiunto nel commit 4). `SO_KEEPALIVE` (attivato nel client Python) fa mandare sonde TCP sulla connessione inattiva e rileva i peer morti, ma con i tempi di default del SO (spesso ~2 ore).

**`Send` / `sendall`: perché il ciclo `while` in `Invia`?** `Send` può mandare meno byte di quelli richiesti (restituisce quanti). `sendall` in Python ripete da solo. Il ciclo `while (inviati < msg.Length)` fa la stessa cosa.

### 5.3 Thread e sincronizzazione

**Perché un thread per client?** `Accept` e `Receive` sono **bloccanti**: un solo thread che aspetta un client non servirebbe gli altri. Un thread per client è semplice. Limiti: ogni thread usa memoria (stack ~1 MB), tanti client → molti thread. Alternative: `async/await` con `ReceiveAsync`, o multiplexing (`Socket.Select`, `epoll`).

**Cos'è una race condition? Dove potrebbe capitare qui?** Più thread leggono/modificano `chats`, `clients`, `chatAperta` contemporaneamente (es. uno fa `clients.Add` mentre un altro itera `clients`: eccezione o dati incoerenti). Si risolve con `lock (lockStato)` intorno a ogni accesso allo stato condiviso.

**Perché `Invia` non è chiamato dentro `lock (lockStato)`?** `Send` può **bloccare** (client lento, buffer pieno). Se lo si facesse tenendo il lock globale, un client lento bloccherebbe tutti. Si copiano i destinatari (`ToList()`) dentro il lock e si invia fuori.

**A cosa serve `lockInvio`, se c'è già `lockStato`?** Sono due cose diverse: `lockStato` protegge i dati condivisi; `lockInvio` (uno **per client**) impedisce che due thread scrivano in contemporanea sulla **stessa** socket, mescolando i byte di due messaggi (es. un messaggio di chat e un "info" nello stesso istante). Stesso motivo di `send_lock` in Python.

**Cos'è un deadlock? Può capitare qui?** Due thread si bloccano a vicenda aspettando lock detenuti dall'altro. Qui no: c'è un solo lock globale di stato (mai preso in modo annidato con un altro lock che un altro thread prende in ordine inverso) e `lockInvio` si prende senza tenere `lockStato`.

**Python: perché `queue.Queue`?** È thread-safe: il thread `_receive` fa `put`, il generatore di `/stream` fa `get`. `get(timeout=15)` + commento `: ping` mantiene viva la connessione SSE. `daemon=True`: il thread non impedisce l'uscita del programma.

### 5.4 Chiusura

**Differenza fra `Shutdown` e `Close`?** `Shutdown(Both)` chiude il flusso (manda il `FIN`, impedisce nuove letture/scritture) ma la socket esiste ancora; `Close` rilascia la risorsa. Prima `Shutdown` (chiusura "ordinata"), poi `Close`. Se `Close` avviene con dati non letti nel buffer di ricezione, il SO può mandare un `RST` invece di un `FIN`: il peer vede "connection reset" (nel test `prova_messaggio_enorme` si gestiscono entrambi i casi).

**Perché `Chiudi()` è nel `finally`?** Qualunque cosa succeda (client che chiude, errore, timeout) si deve sempre togliere il client da `clients` e rilasciare la socket.

### 5.5 Flask, SSE e il resto

**Perché c'è Flask in mezzo?** Un browser non può aprire socket TCP "grezze". Quindi il browser parla HTTP con Flask, e Flask fa da **proxy/gateway** TCP verso il server C#.

**Perché SSE (`EventSource`) e non polling o WebSocket?** Il server deve **inviare** messaggi quando vuole (messaggi degli altri). Polling: ripeti richieste anche a vuoto. SSE: una connessione HTTP aperta, il server scrive `data: ...\n\n`, il browser ricollega da solo; solo server → browser (i comandi vanno con `fetch POST`). WebSocket: bidirezionale su un'unica connessione, più potente ma più complesso.

**Perché `client` è una variabile globale in Flask?** Un solo utente per istanza di Flask; un'istanza = un browser = una socket. Con più utenti serve una sessione per utente (dizionario per id sessione).

### 5.6 Sicurezza e robustezza

**Ci sono problemi di sicurezza?** Sì, da elencare:
- Nessuna **autenticazione**: il nome lo dichiara il client; chiunque può usare il nome di un altro quando è libero.
- Nessuna **cifratura**: i dati viaggiano in chiaro (soluzione: TLS, `SslStream` in C#, `ssl` in Python).
- **Denial of service**: client che non mandano mai il terminatore (risolto: `MaxMessaggioBytes`), client che aprono migliaia di connessioni (nessun limite totale), client inattivi (risolto: `ReceiveTimeout`).
- Input non fidato: il JSON viene deserializzato in oggetti tipizzati, `JsonException` gestita; il testo nel browser è inserito con `textContent` (non `innerHTML`), quindi niente XSS.

**Perché `chats.json` si salva con `.tmp` + `File.Move(..., true)`?** Scrittura **atomica**: se il programma si ferma mentre scrive, il file vecchio resta intatto; non si ottiene mai un JSON a metà.

**`AllowTrailingCommas` / `WhenWritingNull`?** La prima accetta JSON con virgola finale; la seconda non scrive i campi `null`, così le risposte contengono solo i campi utili.

**Come garantisce la privacy delle chat private?** Lo decide il **server** (`ControllaAccesso`): solo i membri ricevono lo storico e i messaggi; gli altri vedono che la chat esiste ma ottengono un errore. Mai affidare il controllo al client.

### 5.7 Domande "trabocchetto" sul codice

- *Cosa succede se due client scelgono lo stesso nome?* Il secondo riceve `errore` ("Nome già in uso"). Il controllo `clients.Any(...)` e l'aggiunta sono **nello stesso lock**, quindi non si può eludere con due richieste simultanee.
- *E se un client manda `messaggi` con testo prima di aprire la chat?* Errore "Prima bisogna aprire la chat" (`chatAperta != chat`).
- *E se manda un JSON non valido?* `JsonException` → `InviaErrore`, la connessione resta aperta (`continue`).
- *Cosa succede se un client si disconnette mentre il server gli sta mandando un broadcast?* `InviaA` cattura `SocketException`/`ObjectDisposedException` e passa oltre: se ne occuperà il thread di quel client.
- *Perché `TrovaChat` cerca per nome **o** id?* Comodità; ma una chat chiamata "3" sarebbe ambigua con la chat di id 3 (limite noto).
- *Se riavvio il server, le chat si perdono?* No, `CaricaChat` le rilegge da `chats.json` (storico, id progressivi). I client connessi e `chatAperta` sì: dopo il riavvio bisogna riconnettersi.

---

## 6. Limiti noti del progetto

Meglio conoscerli e dirli tu, prima che li trovi il docente.

1. `SalvaChat()` riscrive **tutto** `chats.json` a ogni messaggio, e lo fa dentro `lockStato`: con molta attività rallenta tutti. Alternativa: salvataggio periodico o su coda.
2. Un thread per client: non scala a migliaia di connessioni (vedi `async`).
3. Il nome utente non è autenticato; niente password, niente TLS.
4. `TrovaChat` ambiguo per chat chiamate come un id.
5. Le chat private memorizzano i membri **per nome**: chi ruba un nome libero eredita l'accesso.
6. Se il server si riavvia, i client Flask non si riconnettono da soli.
7. Flask supporta un solo utente (socket globale).
8. `data += ...` concatena stringhe in un ciclo: va bene per messaggi piccoli; un `StringBuilder` sarebbe più efficiente.
9. Con il timeout di 10 minuti i client web inattivi vengono scollegati.
10. L'interfaccia web non mostra ancora `info`, `utenti`, `privato` (solo il server e `console_client.py` li usano).

---

## 7. Strategia per i 30 minuti

1. **Minuti 0-3**: leggi bene la richiesta e ripetila al docente con parole tue ("quindi devo aggiungere un comando che...?"). Decidi *dove* si tocca: solo server? anche client?
2. **Se la richiesta è un nuovo comando**: applica la ricetta 4.1. Comincia dal C# (`case` + metodo + campo in `Risposta`), poi Flask, poi JS **solo se richiesto**.
3. **Minuti 3-20**: modifica **poco alla volta** e prova dopo ogni passo (`dotnet run` + `console_client.py` o `tests/test_server.py`). Un errore trovato subito costa 1 minuto, trovato alla fine 10.
4. **Mentre scrivi, spiega ad alta voce** cosa fai e perché (lock, terminatore, thread).
5. **Se ti blocchi**: dillo, spiega l'idea e scrivi la parte di cui sei sicuro. Un'idea corretta con un errore di sintassi vale più di niente.
6. **Ultimi minuti**: ripassa le domande di 5.2 e 5.3 (framing e thread): sono le più probabili.

---

## 8. Come provare

```bash
# terminale 1: server (richiede .NET SDK 10, come in backend.csproj)
cd backend
dotnet run

# terminale 2: prove automatiche
python tests/test_server.py

# oppure un client a mano, in due terminali diversi
python client/console_client.py

# client web (interfaccia browser)
pip install -r requirements.txt
python client/main.py     # poi apri http://127.0.0.1:8000
```

Se le prove falliscono, il nome della prova dice cosa non va; le prove usano nomi casuali, quindi si possono rilanciare senza riavviare il server.
