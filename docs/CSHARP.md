# Il server C# spiegato

File: `backend/Program.cs` (il server) e `backend/Comandi.cs` (le modifiche aggiunte, in una `partial class`).
Progetto: `backend/backend.csproj`, .NET 10, `Nullable` abilitato, `ImplicitUsings` disabilitato (per questo ogni file ha i suoi `using`).

## Indice

1. [Come sono organizzati i file](#1-come-sono-organizzati-i-file)
2. [Avvio e ciclo di `Accept`](#2-avvio-e-ciclo-di-accept)
3. [Lo stato: cosa è condiviso e cosa è di un solo client](#3-lo-stato-cosa-è-condiviso-e-cosa-è-di-un-solo-client)
4. [Il thread di un client: `DoClient`](#4-il-thread-di-un-client-doclient)
5. [Ricevere: `RiceviMessaggio` (framing)](#5-ricevere-ricevimessaggio-framing)
6. [Smistare i comandi: `Gestisci`](#6-smistare-i-comandi-gestisci)
7. [I comandi uno per uno](#7-i-comandi-uno-per-uno)
8. [Inviare: `Invia`, `InviaA`, `InviaATutti`](#8-inviare-invia-inviaa-inviaatutti)
9. [Salvare e caricare le chat](#9-salvare-e-caricare-le-chat)
10. [Chiudere un client: `Chiudi`](#10-chiudere-un-client-chiudi)
11. [Le classi dei dati e il JSON](#11-le-classi-dei-dati-e-il-json)
12. [Una sessione completa, passo per passo](#12-una-sessione-completa-passo-per-passo)
13. [Il pattern da ricordare](#13-il-pattern-da-ricordare)

---

## 1. Come sono organizzati i file

```
Program.cs
 ├─ class SynchronousSocketListener   Main + StartListening: socket in ascolto, Accept, un thread per client
 ├─ partial class ClientManager       un oggetto per ogni client connesso: riceve, smista, risponde
 ├─ class Messaggio                   JSON che arriva dal client
 ├─ class Risposta                    JSON che il server manda al client
 ├─ class ChatInfo                    versione "leggera" di una chat (per la lista)
 ├─ class Chat                        una chat completa (membri e messaggi), salvata su file
 └─ class MessaggioChat               un messaggio dentro una chat

Comandi.cs                            (le modifiche, vedi sotto)
 ├─ partial class ClientManager       utenti, privato, esci, limiti, avvisi, timestamp
 └─ partial class Messaggio / Risposta / MessaggioChat    campi nuovi
```

**`partial class`**: una classe può essere scritta in più file; il compilatore li unisce come se fosse un unico file. Qui serve a tenere le modifiche separate dal codice originale: `Program.cs` contiene solo le righe che richiamano le funzioni nuove, segnate con il commento `// modifica: vedi Comandi.cs`.
Dentro `Comandi.cs` si possono usare anche i membri `private` di `Program.cs` (`clients`, `lockStato`, `Invia`...), perché per il compilatore è la stessa classe.

---

## 2. Avvio e ciclo di `Accept`

```csharp
public static int Main(String[] args) {
    StartListening();
    return 0;
}
```

`StartListening` fa, in ordine:

1. **`IPAddress.Any` e `new IPEndPoint(ipAddress, 5000)`**: l'indirizzo locale su cui ascoltare (`Any` = tutte le schede di rete) e la porta 5000.
2. **`new Socket(AddressFamily, SocketType.Stream, ProtocolType.Tcp)`**: crea la socket "di ascolto". `Stream` + `Tcp` = connessione TCP a flusso di byte.
3. **`ClientManager.CaricaChat()`**: rilegge `chats.json` (se esiste) prima di accettare client.
4. **`listener.Bind(localEndPoint)`**: associa la socket alla porta. Fallisce se la porta è già occupata.
5. **`listener.Listen(10)`**: mette la socket in ascolto; `10` è il *backlog* (quante connessioni già stabilite possono aspettare di essere accettate).
6. **`while (true)`**:
   ```csharp
   Socket handler = listener.Accept();                       // blocca finché arriva un client
   ClientManager clientThread = new ClientManager(handler);  // un oggetto per quel client
   Thread t = new Thread(new ThreadStart(clientThread.DoClient));
   t.Start();                                                // e un thread che lo serve
   ```
   `Accept` restituisce una **nuova socket** (`handler`) collegata a quel client; la `listener` resta in ascolto. Il thread principale torna subito ad `Accept` e può accettare il client successivo mentre il thread appena creato gestisce il precedente.

Il `try/catch` intorno al ciclo stampa l'eccezione e il programma termina (`Press ENTER to continue...`).

---

## 3. Lo stato: cosa è condiviso e cosa è di un solo client

Dentro `ClientManager` ci sono due tipi di campi.

**`static`: uno solo per tutto il server, condiviso da tutti i thread**

| Campo | Cosa contiene |
|---|---|
| `lockStato` | l'oggetto usato per `lock`: protegge i tre campi sotto |
| `chats` | lista di tutte le chat (`List<Chat>`) |
| `clients` | lista dei client **connessi** (`List<ClientManager>`) |
| `prossimoId` | prossimo `chat_id` da assegnare |
| `jsonOptions`, `fileOptions` | opzioni di serializzazione JSON (sola lettura) |

**di istanza: uno per ogni client**

| Campo | Cosa contiene |
|---|---|
| `clientSocket` | la socket di quel client |
| `lockInvio` | lock per scrivere sulla socket (vedi sezione 8) |
| `decoder`, `bytes`, `chars` | buffer per leggere e decodificare UTF-8 |
| `data` | testo ricevuto e **non ancora elaborato** (il "resto" fra un messaggio e l'altro) |
| `connesso`, `sender`, `chatAperta` | stato del client: ha fatto login? come si chiama? quale chat ha aperta? |

> `connesso`, `sender` e `chatAperta` sono dell'oggetto ma **altri thread li leggono** (es. `clients.Where(c => c.chatAperta == chat)` in `Messaggi`). Per questo si leggono e scrivono sempre dentro `lock (lockStato)`.

### Cosa fa `lock`

`lock (lockStato) { ... }` fa entrare **un solo thread alla volta** nel blocco. Gli altri aspettano. Serve perché `List<T>` non è thread-safe: se un thread fa `clients.Add(...)` mentre un altro percorre `clients`, il risultato è un'eccezione o dati incoerenti (*race condition*).

---

## 4. Il thread di un client: `DoClient`

```csharp
public void DoClient() {
    try {
        bool aperto = true;
        while (aperto) {
            string? testo = RiceviMessaggio();
            if (testo == null) break;               // il client ha chiuso il socket
            ...deserializza...
            aperto = Gestisci(messaggio);           // false solo per "chiusura"
        }
    }
    catch (SocketException e) { ... }               // errore di rete / timeout
    catch (ObjectDisposedException) { }
    finally { Chiudi(); }                           // sempre, in ogni caso
}
```

Cosa succede a ogni giro del ciclo:

1. `RiceviMessaggio()` blocca fino a un messaggio completo, oppure ritorna `null` se il client ha chiuso.
2. `JsonSerializer.Deserialize<Messaggio>(testo, jsonOptions)`: trasforma il testo in un oggetto.
   - Se il testo non è JSON valido → `JsonException` → il client riceve `errore: "Json non valido"` e il ciclo continua (`continue`): la connessione **non** si chiude.
   - Se manca `type` → `errore: "Campo type mancante"`.
3. `Gestisci(messaggio)` esegue il comando e ritorna `true` (continua) o `false` (esci dal ciclo).

Il blocco `finally` chiama `Chiudi()` **qualunque cosa sia successa**: il client si è disconnesso, c'è stato un errore, è scaduto il timeout. Così nessun client resta "fantasma" in `clients`.

---

## 5. Ricevere: `RiceviMessaggio` (framing)

Il problema: TCP è un **flusso di byte** senza confini. Una `Receive` può restituire mezzo messaggio, un messaggio, o un messaggio e mezzo. Soluzione del progetto: ogni messaggio termina con `Terminatore = "\n\n\n"`.

```csharp
while ((indice = data.IndexOf(Terminatore)) < 0) {      // finché in data non c'è un messaggio completo
    int bytesRec = clientSocket.Receive(bytes);          // blocca, legge fino a 1024 byte
    if (bytesRec == 0) return null;                      // 0 byte = il client ha chiuso
    int numChars = decoder.GetChars(bytes, 0, bytesRec, chars, 0);
    data += new string(chars, 0, numChars);              // accoda il testo decodificato
    if (BufferTroppoGrande()) return null;               // (modifica) anti-abuso
}
string testo = data[..indice];                            // tutto prima del terminatore = il messaggio
data = data[(indice + Terminatore.Length)..];             // quello che avanza resta per il prossimo
return testo;
```

Esempio. Il client manda `{"a":1}\n\n\n{"b":2}\n\n\n` ma arriva in due pezzi:

| Giro | `Receive` legge | `data` dopo | Risultato |
|---|---|---|---|
| 1 | `{"a":1}\n\n\n{"b"` | `{"a":1}\n\n\n{"b"` | terminatore trovato → restituisce `{"a":1}`; `data` = `{"b"` |
| 2 (chiamata successiva) | `:2}\n\n\n` | `{"b":2}\n\n\n` | restituisce `{"b":2}`; `data` = `` |

Punti chiave:
- **`Decoder`** invece di `Encoding.GetString`: un carattere UTF-8 può essere lungo più byte e una `Receive` può finire a metà; il `Decoder` ricorda i byte incompleti e li completa alla lettura dopo.
- **`data` è un campo**, non una variabile locale: deve sopravvivere fra una chiamata e l'altra, perché contiene l'inizio del messaggio successivo.
- Se `data` ha già un messaggio completo (arrivato insieme al precedente), il `while` non viene eseguito e non si chiama `Receive`.

---

## 6. Smistare i comandi: `Gestisci`

Prima controlla il login:

```csharp
if (!giaConnesso && messaggio.type != "connessione" && messaggio.type != "chiusura") {
    InviaErrore("Prima bisogna mandare il messaggio di connessione");
    return true;
}
```

Poi lo `switch` sul campo `type`:

| `type` | Metodo | Ritorno |
|---|---|---|
| `connessione` | `Connessione(messaggio.sender)` | `true` |
| `crea` | `CreaChat(name, is_private ?? false)` | `true` |
| `messaggi` | `Messaggi(name, content_message)` | `true` |
| `utenti` | `Utenti()` | `true` |
| `privato` | `Privato(dest, content_message)` | `true` |
| `esci` | `EsciDallaChat()` | `true` |
| `chiusura` | risponde `chiusura` | **`false`** (esce dal ciclo di `DoClient`) |
| altro | `errore: "Type sconosciuto: ..."` | `true` |

`messaggio.is_private ?? false`: `is_private` è `bool?` (può essere assente); `??` dà `false` se è `null`.

---

## 7. I comandi uno per uno

### `Connessione(nome)`: il login

Dentro il lock, solo se non sei già connesso:
- nome vuoto → errore `Campo sender mancante`;
- `clients.Any(c => c.sender == nome)` → errore `Nome già in uso...`;
- altrimenti `sender = nome`, `connesso = true`, `clients.Add(this)`.

Controllo e aggiunta stanno **nello stesso lock**: due client che scelgono lo stesso nome nello stesso istante non possono passare entrambi.
Poi, fuori dal lock, risponde `connessione` con la lista delle chat e, se è un nuovo ingresso, avvisa gli altri (`AvvisaIngresso`).
La variabile locale `nuovo` serve a non annunciare di nuovo chi rimanda `connessione` quando è già connesso.

### `CreaChat(name, isPrivate)`

Nome vuoto → errore. Dentro il lock: se `TrovaChat(name)` trova già una chat con quel nome (o id) → errore; altrimenti crea la `Chat` con `chat_id = (prossimoId++).ToString()`, mette il creatore in `members`, la aggiunge a `chats` e chiama `SalvaChat()`. Fuori dal lock: `InviaATutti(crea ...)` con la nuova lista, così **tutti** vedono apparire la chat.

### `Messaggi(name, contentMessage)`: apertura e invio

Un solo comando con due significati, deciso da `content_message`:

| Caso | Cosa fa |
|---|---|
| `content_message` vuoto | **Apre** la chat: `ControllaAccesso(chat)`; se ok `chatAperta = chat` e risponde con lo **storico** (`messages`) |
| `content_message` presente | **Invia**: richiede che la chat sia quella aperta (`chatAperta == chat`), aggiunge `MessaggioChat` (con timestamp), salva, e manda la `Risposta` a **tutti i client che hanno quella chat aperta** (anche al mittente) |

Errori possibili: chat inesistente, accesso negato, "Prima bisogna aprire la chat", messaggio troppo lungo.

Struttura importante del metodo: dentro il lock si **calcolano** `errore`, `risposta` e `destinatari`; **fuori** dal lock si invia. Vedi sezione 13.

### `ControllaAccesso(chat)`: chi può aprire una chat

Va chiamato **dentro** il lock (lo dice il commento).

- **Chat privata**: chi è già in `members` entra; se `members.Count >= MaxPrivata (2)` errore; altrimenti il primo che apre diventa il secondo partecipante (si aggiunge e si salva).
- **Chat pubblica**: chi è già in `members` entra (correzione del bug); se `Count >= MaxPubblica (5)` errore; altrimenti si aggiunge.

### `Utenti()` (in `Comandi.cs`)

Copia i nomi di `clients` in una lista **dentro il lock**, poi risponde fuori dal lock con `type: "utenti"` e `users`.

### `Privato(dest, contentMessage)` (in `Comandi.cs`)

Controlla campi e lunghezza, cerca il destinatario in `clients` (dentro il lock), esclude se stesso. Poi manda **due** risposte: al destinatario `{type: "privato", sender, content_message}`; al mittente la stessa cosa con in più `name = dest`, come conferma. Non passa dalle chat: non viene salvato.

### `EsciDallaChat()` (in `Comandi.cs`)

Se `chatAperta` non è `null`: se pubblica toglie il client da `members` (libera il posto), poi `chatAperta = null` e risponde `esci`. Se non ha nessuna chat aperta → errore.

---

## 8. Inviare: `Invia`, `InviaA`, `InviaATutti`

```csharp
private void Invia(Risposta risposta) {
    string json = JsonSerializer.Serialize(risposta, jsonOptions);
    byte[] msg = Encoding.UTF8.GetBytes(json + Terminatore);
    lock (lockInvio) {
        int inviati = 0;
        while (inviati < msg.Length) {
            inviati += clientSocket.Send(msg, inviati, msg.Length - inviati, SocketFlags.None);
        }
    }
}
```

- **Serializza** in JSON, **aggiunge il terminatore**, converte in byte UTF-8.
- **`while`**: `Send` può inviare *meno* byte di quelli chiesti e restituisce quanti ne ha mandati; si ripete dal punto in cui si è fermato.
- **`lockInvio`** (uno per client): se due thread scrivono sulla stessa socket contemporaneamente (es. un messaggio di chat e un avviso nello stesso istante) i byte si mescolano e il client riceve JSON rotto. Il lock mette i messaggi in fila.

| Metodo | Cosa fa |
|---|---|
| `Invia(risposta)` | manda a **questo** client |
| `InviaErrore(testo)` | `Invia` di `{type: "errore", content_message: testo}` |
| `InviaA(lista, risposta)` | manda a una lista di client; se uno è caduto (`SocketException`, `ObjectDisposedException`) lo ignora: se ne occuperà il suo thread |
| `InviaATutti(risposta)` | copia `clients` dentro il lock, poi `InviaA` fuori dal lock |
| `InviaAgliAltri(risposta, escluso)` (`Comandi.cs`) | come `InviaATutti` ma salta un client (usato per "X è entrato") |

**Perché non si invia mai dentro `lockStato`?** `Send` può bloccarsi se il client è lento. Con il lock globale tenuto, bloccherebbe l'intero server. Per questo si fa una **copia** dei destinatari (`ToList()`, `new List<>(clients)`) dentro il lock e si invia dopo.

---

## 9. Salvare e caricare le chat

**`SalvaChat()`**: serializza `chats` (con `WriteIndented`, leggibile) in `chats.json.tmp` e poi `File.Move(tmp, FileChat, true)` che lo rinomina sovrascrivendo il vecchio. Se il programma si ferma durante la scrittura, il file vecchio resta intatto (scrittura **atomica**). Va chiamato dentro il lock, perché legge `chats`. Viene chiamato a ogni nuova chat, a ogni messaggio e quando un client diventa il secondo membro di una chat privata.

**`CaricaChat()`**: all'avvio, se `chats.json` esiste, lo deserializza. Poi:
- svuota `members` delle chat **pubbliche** (nessuno è ancora connesso);
- ricalcola `prossimoId` come (id massimo trovato + 1), così gli id nuovi non si ripetono.
Se il file è rovinato (`JsonException`/`IOException`) stampa l'errore e parte con zero chat.

---

## 10. Chiudere un client: `Chiudi`

Ordine delle operazioni:

1. **Dentro il lock**: `clients.Remove(this)` (se era in lista, memorizza il nome per l'avviso), toglie il client da `members` di tutte le chat **pubbliche**, azzera `connesso` e `chatAperta`.
2. `clientSocket.Shutdown(SocketShutdown.Both)`: chiusura ordinata (manda il `FIN`). Può lanciare eccezione se la socket è già chiusa: ignorata.
3. `clientSocket.Close()`: rilascia la risorsa.
4. Stampa `Connessione chiusa`.
5. Se era connesso, `AvvisaUscita(nome)`: manda a tutti `info: "X è uscito"`. Si fa **dopo** aver tolto il client da `clients`, quindi il messaggio non viene mandato a chi è appena uscito.

---

## 11. Le classi dei dati e il JSON

| Classe | Direzione | Campi |
|---|---|---|
| `Messaggio` | client → server | `type`, `name`, `content_message`, `sender`, `is_private`, `dest` |
| `Risposta` | server → client | `type`, `name`, `sender`, `content_message`, `chats`, `messages`, `users`, `timestamp` |
| `ChatInfo` | dentro `Risposta.chats` | `chat_id`, `name`, `is_private` |
| `Chat` | in memoria e su file | `chat_id`, `name`, `is_private`, `members`, `messaggi` |
| `MessaggioChat` | dentro `Chat` | `sender`, `content_message`, `timestamp` |

- I nomi delle proprietà sono in minuscolo con underscore **perché devono coincidere con le chiavi del JSON**: `System.Text.Json` associa per nome.
- I campi `string?`/`bool?` sono facoltativi: se il client non li manda restano `null`.
- `ChatInfo` esiste per non mandare ai client l'elenco dei `members` e i messaggi di ogni chat quando serve solo la lista.
- **`jsonOptions`**: `AllowTrailingCommas` (accetta `[1,2,]`) e `WhenWritingNull` (i campi `null` non vengono scritti, così ogni risposta contiene solo i campi utili).
- **`fileOptions`**: `WriteIndented` per `chats.json`, leggibile a occhio.
- `timestamp` in `MessaggioChat` è `string?` così i messaggi vecchi (salvati prima della modifica, senza il campo) si caricano senza errori.

---

## 12. Una sessione completa, passo per passo

Due client, Anna e Bruno. `→` è un messaggio verso il server, `←` verso il client (ogni riga termina con `\n\n\n`).

```
Anna  → {"type":"connessione","sender":"Anna"}
Anna  ← {"type":"connessione","chats":[]}

Bruno → {"type":"connessione","sender":"Bruno"}
Bruno ← {"type":"connessione","chats":[]}
Anna  ← {"type":"info","content_message":"Bruno è entrato"}

Anna  → {"type":"crea","name":"generale","is_private":false}
Anna  ← {"type":"crea","name":"generale","chats":[{"chat_id":"1","name":"generale","is_private":false}]}
Bruno ← (stessa risposta: InviaATutti)

Anna  → {"type":"messaggi","name":"generale"}                      apre la chat
Anna  ← {"type":"messaggi","name":"generale","messages":[]}         storico vuoto
Bruno → {"type":"messaggi","name":"generale"}
Bruno ← {"type":"messaggi","name":"generale","messages":[]}

Anna  → {"type":"messaggi","name":"generale","content_message":"ciao"}
Anna  ← {"type":"messaggi","name":"generale","sender":"Anna","content_message":"ciao","timestamp":"16:30:05"}
Bruno ← (stesso messaggio: ha la chat aperta)

Bruno → {"type":"privato","dest":"Anna","content_message":"psst"}
Anna  ← {"type":"privato","sender":"Bruno","content_message":"psst"}
Bruno ← {"type":"privato","sender":"Bruno","name":"Anna","content_message":"psst"}   conferma

Bruno → {"type":"chiusura"}
Bruno ← {"type":"chiusura"}                                          il server chiude la socket di Bruno
Anna  ← {"type":"info","content_message":"Bruno è uscito"}
```

---

## 13. Il pattern da ricordare

Quasi ogni metodo che usa lo stato condiviso ha questa forma:

```csharp
string? errore = null;
Risposta? risposta = null;

lock (lockStato) {
    // 1. leggo/modifico lo stato condiviso
    // 2. decido: errore oppure risposta, e COPIO i destinatari
}

// 3. fuori dal lock: mando sulla rete
if (errore != null) InviaErrore(errore);
else Invia(risposta!);
```

**Dentro il lock**: stato condiviso (`chats`, `clients`, `members`, `chatAperta`, `SalvaChat`). **Fuori dal lock**: tutto ciò che scrive sulla socket (`Invia*`).

Se durante l'interrogazione aggiungi un comando e segui questo schema, il codice sarà corretto anche con più client.
