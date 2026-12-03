# Il client Python spiegato

File: `client/main.py` (il client "ponte" Flask) e `client/console_client.py` (client da terminale, solo socket).
Per il lato browser: `client/templates/index.html`, `client/static/index.js`, `client/static/style.css`.
Dipendenze (`requirements.txt`): `Flask`, `python-dotenv`.

## Indice

1. [Due client, due scopi](#1-due-client-due-scopi)
2. [`main.py`: configurazione](#2-mainpy-configurazione)
3. [`SocketCommunication`: la socket verso il server C#](#3-socketcommunication-la-socket-verso-il-server-c)
4. [Le funzioni di appoggio: `readJson` e `inoltra`](#4-le-funzioni-di-appoggio-readjson-e-inoltra)
5. [Le route Flask](#5-le-route-flask)
6. [Il flusso completo: dal click alla risposta](#6-il-flusso-completo-dal-click-alla-risposta)
7. [Il lato browser: `index.js` in breve](#7-il-lato-browser-indexjs-in-breve)
8. [`console_client.py`: il client senza Flask](#8-console_clientpy-il-client-senza-flask)
9. [Thread e lock: riassunto](#9-thread-e-lock-riassunto)
10. [Come aggiungere un comando](#10-come-aggiungere-un-comando)
11. [Errori e codici HTTP](#11-errori-e-codici-http)

---

## 1. Due client, due scopi

| | `main.py` (Flask) | `console_client.py` |
|---|---|---|
| Interfaccia | Pagina web nel browser | Terminale |
| Chi parla con il server C# | Flask, per conto del browser | Il programma stesso |
| Perché esiste | Un browser **non può** aprire socket TCP grezze: serve un programma intermedio | Mostrare il protocollo "nudo" e provare il server |
| Thread | Flask (richieste) + un thread che legge dalla socket | Il main (tastiera) + un thread che legge dalla socket |

In entrambi la parte socket è la stessa: connessione TCP, messaggi JSON terminati da `\n\n\n`, un thread che legge e un `lock` per scrivere.

```
Browser ──fetch POST──▶ Flask ──socket TCP──▶ Server C#
Browser ◀──SSE /stream── Flask ◀──thread _receive── Server C#
```

---

## 2. `main.py`: configurazione

```python
load_dotenv()
IP_ADDRESS      = os.getenv("IP_ADDRESS", "127.0.0.1")
IP_ADDRESS_PORT = int(os.getenv("IP_ADDRESS_PORT", "5000"))   # porta del server C#
FLASK_PORT      = int(os.getenv("FLASK_PORT", "8000"))        # porta di Flask
TERMINATORE     = b"\n\n\n"
```

- `load_dotenv()` legge il file `.env` (non è nel repository, è in `.gitignore`) e mette le variabili in `os.environ`. `os.getenv(nome, default)` usa il default se la variabile manca.
- `IP_ADDRESS` e `IP_ADDRESS_PORT` dicono **dove si trova il server C#**. Per usare un server su un altro PC basta mettere il suo IP nel `.env`.
- `FLASK_PORT` è la porta del sito web: deve essere **diversa** da 5000, altrimenti le due porte si scontrano.
- `TERMINATORE` è `bytes` (`b"..."`) perché la socket lavora con byte. Deve essere **identico** al `Terminatore` del server C#.
- Le variabili globali `client` e `client_lock`: `client` è l'unica connessione al server (un utente per Flask); `client_lock` protegge la lettura/scrittura di quella variabile.

---

## 3. `SocketCommunication`: la socket verso il server C#

```python
class SocketCommunication:
    def __init__(self):
        self.client = socket.create_connection((IP_ADDRESS, IP_ADDRESS_PORT), timeout=5)
        self.client.settimeout(None)
        self.client.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
        self.queue = queue.Queue()
        self.active = True
        self.send_lock = threading.Lock()
        threading.Thread(target=self._receive, daemon=True).start()
```

| Riga | Significato |
|---|---|
| `create_connection(..., timeout=5)` | Risolve l'indirizzo, crea la socket TCP e fa `connect`. Se il server non risponde entro 5 secondi lancia un `OSError` |
| `settimeout(None)` | Dopo la connessione, `recv` torna **bloccante** senza limite (altrimenti il thread riceve un'eccezione dopo 5 secondi di silenzio) |
| `SO_KEEPALIVE` | Il sistema operativo manda sonde sulla connessione inattiva per accorgersi se l'altro lato è sparito |
| `queue.Queue()` | Coda **thread-safe**: il thread di lettura ci mette i messaggi, `/stream` li prende |
| `active` | `True` finché la socket è utilizzabile |
| `send_lock` | Evita che due richieste Flask scrivano contemporaneamente sulla stessa socket mescolando i byte |
| `Thread(..., daemon=True)` | Il thread di lettura parte subito. `daemon=True`: non impedisce al programma di terminare |

### `_receive`: il thread di lettura

```python
buffer = b""
while self.active:
    try:
        data = self.client.recv(2048)
    except OSError:
        break
    if not data:
        break
    buffer += data
    while TERMINATORE in buffer:
        row, buffer = buffer.split(TERMINATORE, 1)
        testo = row.decode("utf-8", errors="replace").strip()
        if testo:
            self.queue.put(testo)
self.active = False
self.queue.put(None)
```

- `recv(2048)` blocca finché arrivano dati (fino a 2048 byte). Ritorna `b""` se il server ha chiuso → `break`. Se la socket viene chiusa da un altro thread, `recv` lancia `OSError` → `break`.
- **Framing**: i byte letti si accodano a `buffer`; finché dentro c'è il terminatore, `split(TERMINATORE, 1)` stacca il primo messaggio (`row`) e lascia il resto in `buffer`. Il `while` interno gestisce più messaggi arrivati insieme; il resto incompleto aspetta la prossima `recv`.
- Il messaggio è **decodificato** da byte a stringa. `errors="replace"` mette un carattere di sostituzione se ci sono byte non UTF-8, invece di lanciare un'eccezione.
- Alla fine (socket chiusa) `queue.put(None)`: il `None` è un **segnale** per `/stream`, "non arriverà più nulla".

> A differenza del server C#, qui si decodifica **dopo** aver isolato un messaggio intero, quindi un carattere UTF-8 spezzato fra due `recv` non causa problemi: i byte sono già completi quando si decodifica. Per questo in Python non serve un `Decoder`.

### `send` e `close`

```python
def send(self, text):
    with self.send_lock:
        self.client.sendall(text.encode("utf-8") + TERMINATORE)
```
`sendall` manda **tutti** i byte (ripete `send` finché servono). Il `with self.send_lock` mette in fila gli invii.

```python
def close(self):
    self.active = False
    try:    self.client.shutdown(socket.SHUT_RDWR)
    except OSError: pass
    self.client.close()
```
`shutdown` chiude entrambi i versi (manda il `FIN` e sveglia il thread bloccato in `recv`), `close` rilascia la socket. Il `try/except` ignora l'errore se era già chiusa.

---

## 4. Le funzioni di appoggio: `readJson` e `inoltra`

### `readJson(type_atteso, campi_richiesti=())`

Controlla la richiesta HTTP prima di toccare la socket. Ritorna una **tupla**: `(dati, None)` se va bene, `(None, risposta_errore)` se no.

1. `request.get_json(silent=True)`: legge il corpo JSON; con `silent=True` ritorna `None` invece di lanciare eccezione se non è JSON.
2. Non è un `dict` → `400 "JSON non valido"`.
3. `dati["type"]` diverso dall'atteso → `400`.
4. Per ogni campo richiesto: manca o è vuoto → `400 "manca il campo 'x'"`.

Uso tipico nelle route:
```python
dati, errore = readJson("crea", ["name"])
if errore:
    return errore
```

### `inoltra(payload)`

```python
with client_lock:
    c = client
if c is None or not c.active:
    return jsonify({"errore": "Non sei connesso al server"}), 409
try:
    c.send(json.dumps(payload))
except OSError:
    return jsonify({"errore": "Connessione con il server persa"}), 502
return jsonify({"status": "ok"})
```

- Copia il riferimento a `client` dentro il lock (poi lo usa fuori).
- Se non c'è connessione → **409** (conflitto: non sei nello stato giusto).
- `json.dumps` trasforma il dizionario in testo JSON, `send` lo spedisce con il terminatore.
- Se la scrittura fallisce → **502** (il server a monte non risponde).
- Se va bene risponde `{"status": "ok"}`. **Questo "ok" significa solo "inviato", non "il server ha accettato".** La risposta vera (o l'errore del server) arriva dallo `/stream`.

---

## 5. Le route Flask

| Route | Metodo | Cosa fa |
|---|---|---|
| `/` | GET | Restituisce `templates/index.html` |
| `/stream` | GET | Flusso SSE con tutto ciò che il server C# manda |
| `/api/connection` | POST | Chiude l'eventuale vecchia socket, ne apre una nuova, manda `connessione` |
| `/api/create` | POST | Manda `crea` con `name` e `is_private` |
| `/api/message` | POST | Manda `messaggi`: apertura (senza testo) o invio (con `content_message`) |
| `/api/close` | POST | Manda `chiusura` |

### `/api/connection`

```python
dati, errore = readJson("connessione", ["sender"])
...
with client_lock:
    if client is not None:        # c'era già una socket: chiudila
        client.close()
        client = None
    try:
        client = SocketCommunication()
    except OSError:
        return jsonify({"errore": "Server non raggiungibile"}), 502
return inoltra({"type": "connessione", "sender": dati["sender"]})
```
`global client` all'inizio della funzione serve per **assegnare** alla variabile globale. La connessione TCP nasce qui, non all'avvio di Flask: ogni login crea una socket nuova. `inoltra` è chiamato **fuori** dal `with`: `inoltra` rimette il lock, e `Lock` non è rientrante (si bloccherebbe da solo).

### `/stream` (Server-Sent Events)

```python
@app.route("/stream")
def stream():
    with client_lock:
        c = client
    def generate():
        if c is None:
            yield "event: chiuso\ndata: -\n\n"
            return
        try:
            while True:
                try:
                    msg = c.queue.get(timeout=15)
                except queue.Empty:
                    yield ": ping\n\n"
                    continue
                if msg is None:
                    yield "event: chiuso\ndata: -\n\n"
                    break
                yield f"data: {msg}\n\n"
        finally:
            c.close()
    return Response(generate(), mimetype="text/event-stream", headers={...})
```

- **SSE**: una risposta HTTP che **non finisce mai**. Il server scrive blocchi di testo; il browser (`EventSource`) li legge uno alla volta.
  - `data: <testo>\n\n` → il browser genera un evento `message` con quel testo (qui è il JSON del server C#);
  - `event: chiuso\ndata: -\n\n` → evento con nome `chiuso` (la socket è chiusa);
  - `: ping\n\n` → una riga che inizia con `:` è un **commento**, ignorata dal browser. Serve a mantenere viva la connessione quando per 15 secondi non arriva nulla.
- `generate()` è un **generatore** (usa `yield`): Flask manda al browser ogni `yield` appena prodotto, senza aspettare la fine.
- `c.queue.get(timeout=15)` aspetta un messaggio per 15 secondi al massimo; `queue.Empty` → manda il ping e riprova.
- `None` dalla coda = socket chiusa → evento `chiuso` e fine.
- `finally: c.close()`: quando il browser chiude lo stream (o la pagina), Flask interrompe il generatore e il `finally` chiude la socket col server. Così **chiudere la scheda disconnette l'utente** dal server C# (Flask se ne accorge al prossimo `yield`, cioè al massimo dopo 15 secondi, quando prova a mandare il ping).
- Headers: `Cache-Control: no-cache` e `X-Accel-Buffering: no` evitano che proxy o cache trattengano i messaggi.

> Per questo `app.run(..., threaded=True)`: ogni richiesta ha il suo thread. Senza, lo `/stream` (sempre aperto) bloccherebbe tutte le altre richieste.

### Le altre route

`/api/create`, `/api/message` e `/api/close` hanno la stessa forma: `readJson` → costruzione del `payload` → `inoltra`.
In `/api/message`, `content_message` viene inserito nel payload **solo se non è vuoto**: senza, il server C# interpreta il messaggio come "apri la chat".

`/api/create` converte sempre `is_private` in `bool(...)` con default `False`.

---

## 6. Il flusso completo: dal click alla risposta

Esempio: l'utente scrive "ciao" nella chat aperta.

1. `formMessaggio` (submit) in `index.js` → `inviaMessaggio(chatCorrente, "ciao")` → `fetch POST /api/message` con `{"type":"messaggi","name":"generale","content_message":"ciao"}`.
2. Flask: `message()` → `readJson` valida → `payload` → `inoltra` → `SocketCommunication.send` scrive il JSON + `\n\n\n` sulla socket.
3. La `fetch` torna **subito** con `{"status":"ok"}`. Il campo di testo viene svuotato.
4. Il server C# elabora e risponde a tutti i client con quella chat aperta.
5. Thread `_receive` di Flask: `recv` → trova il terminatore → `queue.put(testo)`.
6. `/stream`: `queue.get` restituisce il testo → `yield "data: {...}\n\n"`.
7. Browser: `sorgente.onmessage` → `JSON.parse` → `gestisciMessaggio(msg)` → `aggiungiMessaggio(sender, testo)` aggiunge una riga alla lista.

Perché **non** si risponde direttamente alla `fetch` con il messaggio del server? Perché le risposte del server non sono legate a una richiesta: possono arrivare in qualsiasi momento (il messaggio di un altro utente, "X è entrato"). Serve un canale sempre aperto (lo stream), indipendente dalle richieste.

---

## 7. Il lato browser: `index.js` in breve

Struttura del file:

| Blocco | Contenuto |
|---|---|
| Elementi della pagina | `document.getElementById(...)` di form, liste, bottoni |
| Stato | `stream` (l'`EventSource`), `mioNome`, `chatCorrente` |
| Chiamate a Flask | `inviaJson(url, payload)` (POST con `fetch`) e una funzione per ogni comando: `connessione`, `creaChat`, `apriChat`, `inviaMessaggio`, `chiudi` |
| Stream | `apriStream` (crea `EventSource("/stream")`, `onmessage`, evento `chiuso`, `onerror`) e `chiudiStream` |
| `gestisciMessaggio(msg)` | `switch (msg.type)`: decide cosa mostrare per ogni tipo di risposta del server |
| Aggiornamento pagina | `mostraListaChat`, `aggiungiMessaggio`, `tornaAlLogin`, `mostraErrore` |
| Eventi | listener dei form e del bottone Esci |

Cose da notare:
- `inviaJson` lancia un errore se la risposta HTTP non è ok, usando il campo `errore` del JSON di Flask. Gli errori **del server C#** invece arrivano dallo stream come `type: "errore"` e `gestisciMessaggio` li mostra con `mostraErrore`.
- Il login (`formConnessione`) fa: `connessione(sender)` e, se va bene, `apriStream()`. La vista cambia (da login a chat) solo quando arriva dallo stream il messaggio `connessione`: cioè quando il server C# ha **accettato** il nome.
- I messaggi si inseriscono con `textContent`, **non** `innerHTML`: se un utente scrive `<script>` appare come testo, non viene eseguito (difesa contro XSS).
- `sorgente.onerror` (stream caduto) e l'evento `chiuso` riportano al login.

---

## 8. `console_client.py`: il client senza Flask

Tre parti.

**`class Connessione`**: la stessa logica di `SocketCommunication` ma **senza thread dentro**, con due metodi comodi:
- `invia(oggetto)`: `json.dumps` + terminatore + `sendall`.
- `ricevi()`: legge dalla socket **finché in `self.buffer` c'è un messaggio completo**, lo restituisce già come dizionario (`json.loads`), oppure `None` se il server ha chiuso. Il `buffer` è un attributo perché il resto deve restare fra una chiamata e l'altra.

**`thread_ricezione(conn)`**: ciclo che chiama `conn.ricevi()` e stampa con `mostra(msg)` (una serie di `if/elif` sul `type`). Gira in un thread `daemon` mentre il thread principale legge la tastiera con `input()`.

**`main()`**: legge il nome, manda `connessione`, poi ciclo di comandi: `/crea`, `/apri`, `/utenti`, `/pm`, `/esci`, `/quit`, oppure testo = messaggio nella chat aperta. `chat_aperta` tiene traccia di quale chat è aperta.

Perché serve un thread? `input()` **blocca** in attesa della tastiera, e `recv` **blocca** in attesa del server. Un solo thread non può aspettare entrambe le cose; con due thread i messaggi degli altri compaiono anche mentre stai scrivendo.

Uso:
```
python client/console_client.py              # server su 127.0.0.1:5000
python client/console_client.py 192.168.1.20 5000
```

---

## 9. Thread e lock: riassunto

| Cosa | Dove | A cosa serve |
|---|---|---|
| Thread `_receive` | uno per connessione | Legge dalla socket senza bloccare Flask |
| `queue.Queue` | `SocketCommunication.queue` | Passa i messaggi dal thread di lettura a `/stream` (thread-safe) |
| `client_lock` | `main.py` | Protegge la variabile globale `client` quando due richieste la leggono/scrivono insieme |
| `send_lock` | `SocketCommunication` | Evita che due `send` contemporanei mescolino i byte |
| Thread di Flask | `threaded=True` | Una richiesta per thread; `/stream` resta aperto senza bloccare le altre |
| `daemon=True` | thread di lettura | Il programma può terminare anche se il thread sta ancora in `recv` |

---

## 10. Come aggiungere un comando

Esempio `utenti`. Il server C# deve già gestirlo (vedi `docs/CSHARP.md`).

**Python (`main.py`)**: una route con la stessa forma delle altre:
```python
@app.route("/api/users", methods=["POST"])
def users():
    # riceve: {"type": "utenti"}
    dati, errore = readJson("utenti")
    if errore:
        return errore
    return inoltra({"type": "utenti"})
```
Se il comando ha campi (es. messaggio privato con `dest` e `content_message`): `readJson("privato", ["dest", "content_message"])` e un payload con quei campi.

**JavaScript (`index.js`)**: funzione e `case`:
```javascript
function chiediUtenti() { return inviaJson("/api/users", { type: "utenti" }); }

// in gestisciMessaggio:
case "utenti":
    aggiungiMessaggio("utenti", msg.users.join(", "));
    break;
case "info":
    aggiungiMessaggio("•", msg.content_message);
    break;
```
Poi un bottone in `index.html` e il suo `addEventListener("click", ...)`.

**Solo socket (senza Flask)**: in `console_client.py` basta un `elif riga == "/utenti": conn.invia({"type": "utenti"})` e un ramo in `mostra`.

---

## 11. Errori e codici HTTP

| Dove | Codice | Quando |
|---|---|---|
| `readJson` | 400 | JSON non valido, `type` sbagliato, campo mancante |
| `inoltra` | 409 | Nessuna connessione col server (nessun login, o già chiusa) |
| `inoltra` | 502 | `send` fallita: il server C# non risponde |
| `/api/connection` | 502 | Impossibile aprire la socket (`Server non raggiungibile`) |

Gli **errori di logica** (nome già in uso, chat piena, chat inesistente...) non sono errori HTTP: sono messaggi `type: "errore"` mandati dal server C# e consegnati dallo `/stream`.
