using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

public class SynchronousSocketListener {

    public static void StartListening() {
        IPAddress ipAddress = IPAddress.Any;
        IPEndPoint localEndPoint = new IPEndPoint(ipAddress, 5000);

        Socket listener = new Socket(ipAddress.AddressFamily,
            SocketType.Stream, ProtocolType.Tcp);

        Console.WriteLine("Timeout : {0}", listener.ReceiveTimeout);

        ClientManager.CaricaChat();

        try {
            listener.Bind(localEndPoint);
            listener.Listen(10);

            while (true) {
                Console.WriteLine("Waiting for a connection...");
                Socket handler = listener.Accept();
                ClientManager clientThread = new ClientManager(handler);
                Thread t = new Thread(new ThreadStart(clientThread.DoClient));
                t.Start();
            }
        }
        catch (Exception e) {
            Console.WriteLine(e.ToString());
        }

        Console.WriteLine("\nPress ENTER to continue...");
        Console.Read();
    }

    public static int Main(String[] args) {
        StartListening();

        return 0;
    }
}

public class ClientManager {

    const string Terminatore = "\n\n\n";
    const string FileChat = "chats.json";
    const int MaxPrivata = 2;
    const int MaxPubblica = 5;
    const int MaxContenuto = 500;          // caratteri massimi di un messaggio di chat
    const int MaxMessaggioBytes = 64 * 1024; // dimensione massima di un messaggio del protocollo (JSON compreso)
    const int TimeoutInattivita = 10 * 60 * 1000; // ms senza ricevere nulla, poi il client viene disconnesso

    static readonly JsonSerializerOptions jsonOptions = new JsonSerializerOptions {
        AllowTrailingCommas = true, // accetta la virgola finale nel json
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull // non scrive i campi null nelle risposte
    };

    static readonly JsonSerializerOptions fileOptions = new JsonSerializerOptions {
        WriteIndented = true
    };

    // Stato condiviso tra tutti i client, protetto da lockStato
    static readonly object lockStato = new object();
    static List<Chat> chats = new List<Chat>();
    static readonly List<ClientManager> clients = new List<ClientManager>();
    static int prossimoId = 1;

    readonly Socket clientSocket;
    readonly object lockInvio = new object(); // più thread possono scrivere sullo stesso socket
    readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    readonly byte[] bytes = new byte[1024];
    readonly char[] chars = new char[1024];
    string data = "";

    // Questi tre campi si leggono e si scrivono solo dentro lock (lockStato)
    bool connesso = false;
    string sender = "";
    Chat? chatAperta = null;

    public ClientManager(Socket clientSocket) {
        this.clientSocket = clientSocket;
        this.clientSocket.ReceiveTimeout = TimeoutInattivita; // Receive lancia SocketException (TimedOut) allo scadere
    }

    public static void CaricaChat() {
        lock (lockStato) {
            if (!File.Exists(FileChat)) return;

            try {
                List<Chat>? lette = JsonSerializer.Deserialize<List<Chat>>(File.ReadAllText(FileChat));

                if (lette != null) chats = lette;

                foreach (Chat chat in chats) {
                    // All'avvio non c'è nessun client connesso: le chat pubbliche partono vuote
                    if (!chat.is_private) chat.members.Clear();
                }

                foreach (Chat chat in chats) {
                    if (int.TryParse(chat.chat_id, out int id) && id >= prossimoId) {
                        prossimoId = id + 1;
                    }
                }

                Console.WriteLine("Chat caricate dal file: {0}", chats.Count);
            }
            catch (Exception e) when (e is JsonException || e is IOException) {
                Console.WriteLine("Impossibile leggere {0}: {1}", FileChat, e.Message);
            }
        }
    }

    private static void SalvaChat() {
        try {
            string temporaneo = FileChat + ".tmp";
            File.WriteAllText(temporaneo, JsonSerializer.Serialize(chats, fileOptions));
            File.Move(temporaneo, FileChat, true);
        }
        catch (IOException e) {
            Console.WriteLine("Impossibile salvare {0}: {1}", FileChat, e.Message);
        }
    }

    public void DoClient() {
        try {
            bool aperto = true;

            while (aperto) {
                string? testo = RiceviMessaggio();

                if (testo == null) break; // il client ha chiuso il socket

                Console.WriteLine("Protocollo di messaggio: {0}", testo);

                Messaggio? messaggio;

                try {
                    messaggio = JsonSerializer.Deserialize<Messaggio>(testo, jsonOptions);
                }
                catch (JsonException) {
                    InviaErrore("Json non valido");

                    continue;
                }

                if (messaggio == null || string.IsNullOrEmpty(messaggio.type)) {
                    InviaErrore("Campo type mancante");

                    continue;
                }

                aperto = Gestisci(messaggio);
            }
        }
        catch (SocketException e) {
            Console.WriteLine("Errore socket: {0}", e.Message);
        }
        catch (ObjectDisposedException) { }
        finally {
            Chiudi();
        }
    }

    // Legge dal socket finchè non c'è un messaggio completo (terminato da \n\n\n).
    // Quello che arriva dopo il terminatore resta in "data" per il messaggio successivo.
    private string? RiceviMessaggio() {
        int indice;

        while ((indice = data.IndexOf(Terminatore)) < 0) {
            int bytesRec = clientSocket.Receive(bytes);

            if (bytesRec == 0) return null;

            int numChars = decoder.GetChars(bytes, 0, bytesRec, chars, 0);
            data += new string(chars, 0, numChars);

            // Un client che non manda mai il terminatore farebbe crescere "data" all'infinito
            if (data.Length > MaxMessaggioBytes && data.IndexOf(Terminatore) < 0) {
                InviaErrore("Messaggio troppo lungo");

                return null; // DoClient esce dal ciclo e chiude la connessione
            }
        }

        string testo = data[..indice];
        data = data[(indice + Terminatore.Length)..];

        return testo;
    }

    private bool Gestisci(Messaggio messaggio) {
        bool giaConnesso;
        lock (lockStato) {
            giaConnesso = connesso;
        }

        if (!giaConnesso && messaggio.type != "connessione" && messaggio.type != "chiusura") {
            InviaErrore("Prima bisogna mandare il messaggio di connessione");

            return true;
        }

        switch (messaggio.type) {
            case "connessione":
                Connessione(messaggio.sender);

                return true;
            case "crea":
                CreaChat(messaggio.name, messaggio.is_private ?? false);

                return true;
            case "messaggi":
                Messaggi(messaggio.name, messaggio.content_message);

                return true;
            case "utenti":
                Utenti();

                return true;
            case "privato":
                Privato(messaggio.dest, messaggio.content_message);

                return true;
            case "esci":
                EsciDallaChat();

                return true;
            case "chiusura":
                Invia(new Risposta { type = "chiusura" });

                return false;
            default:
                InviaErrore("Type sconosciuto: " + messaggio.type);

                return true;
        }
    }

    private void Connessione(string? nome) {
        string? errore = null;
        bool nuovo = false;

        lock (lockStato) {
            if (!connesso) {
                if (string.IsNullOrWhiteSpace(nome)) {
                    errore = "Campo sender mancante";
                }
                else if (clients.Any(c => c.sender == nome)) {
                    errore = "Nome già in uso da un altro client connesso";
                }
                else {
                    sender = nome;
                    connesso = true;
                    nuovo = true;
                    clients.Add(this);
                }
            }
        }

        if (errore != null) {
            InviaErrore(errore);

            return;
        }

        Invia(new Risposta { type = "connessione", chats = ShowListChat() });

        // Gli altri client vengono avvisati solo alla prima connessione, non se il messaggio viene ripetuto
        if (nuovo) {
            InviaATutti(new Risposta { type = "info", content_message = nome + " è entrato" }, this);
        }
    }

    private void CreaChat(string? name, bool isPrivate) {
        if (string.IsNullOrWhiteSpace(name)) {
            InviaErrore("Nome della chat mancante");

            return;
        }

        string? errore = null;

        lock (lockStato) {
            if (TrovaChat(name) != null) {
                errore = "Esiste già una chat con questo nome";
            }
            else {
                Chat chat = new Chat {
                    chat_id = (prossimoId++).ToString(),
                    name = name,
                    is_private = isPrivate
                };

                chat.members.Add(sender);

                chats.Add(chat);
                SalvaChat();
            }
        }

        if (errore != null) {
            InviaErrore(errore);

            return;
        }

        InviaATutti(new Risposta { type = "crea", name = name, chats = ShowListChat() });
    }

    private void Messaggi(string? name, string? contentMessage) {
        if (string.IsNullOrWhiteSpace(name)) {
            InviaErrore("Nome della chat mancante");

            return;
        }

        if (contentMessage != null && contentMessage.Length > MaxContenuto) {
            InviaErrore("Messaggio troppo lungo: massimo " + MaxContenuto + " caratteri");

            return;
        }

        string? errore = null;
        Risposta? risposta = null;
        List<ClientManager>? destinatari = null;

        lock (lockStato) {
            Chat? chat = TrovaChat(name);

            if (chat == null) {
                errore = "Chat inesistente";
            }
            else if (string.IsNullOrEmpty(contentMessage)) {
                // Apertura della chat
                errore = ControllaAccesso(chat);

                if (errore == null) {
                    chatAperta = chat;
                    risposta = new Risposta {
                        type = "messaggi",
                        name = chat.name,
                        messages = new List<MessaggioChat>(chat.messaggi)
                    };
                }
            }
            else if (chatAperta != chat) {
                errore = "Prima bisogna aprire la chat";
            }
            else {
                // Nuovo messaggio
                string ora = DateTime.Now.ToString("HH:mm:ss");

                chat.messaggi.Add(new MessaggioChat { sender = sender, content_message = contentMessage, timestamp = ora });
                SalvaChat();

                risposta = new Risposta {
                    type = "messaggi",
                    name = chat.name,
                    sender = sender,
                    content_message = contentMessage,
                    timestamp = ora
                };
                destinatari = clients.Where(c => c.chatAperta == chat).ToList();
            }
        }

        if (errore != null) {
            InviaErrore(errore);
        }
        else if (destinatari != null) {
            InviaA(destinatari, risposta!);
        }
        else {
            Invia(risposta!);
        }
    }

    // type "utenti": elenco dei nomi dei client connessi
    private void Utenti() {
        List<string> nomi;

        lock (lockStato) {
            nomi = clients.Select(c => c.sender).ToList();
        }

        Invia(new Risposta { type = "utenti", users = nomi });
    }

    // type "privato": messaggio diretto a un solo client (campo dest), fuori da ogni chat
    private void Privato(string? dest, string? contentMessage) {
        if (string.IsNullOrWhiteSpace(dest) || string.IsNullOrEmpty(contentMessage)) {
            InviaErrore("Campi dest e content_message obbligatori");

            return;
        }

        if (contentMessage.Length > MaxContenuto) {
            InviaErrore("Messaggio troppo lungo: massimo " + MaxContenuto + " caratteri");

            return;
        }

        ClientManager? destinatario;

        lock (lockStato) {
            destinatario = clients.FirstOrDefault(c => c.sender == dest);
        }

        if (destinatario == null) {
            InviaErrore("Utente non connesso: " + dest);

            return;
        }

        if (destinatario == this) {
            InviaErrore("Non puoi scrivere a te stesso");

            return;
        }

        // Il destinatario vede chi scrive, il mittente riceve la conferma con il nome del destinatario
        InviaA(new List<ClientManager> { destinatario },
            new Risposta { type = "privato", sender = sender, content_message = contentMessage });
        Invia(new Risposta { type = "privato", sender = sender, name = dest, content_message = contentMessage });
    }

    // type "esci": il client lascia la chat aperta (nelle pubbliche libera anche il posto)
    private void EsciDallaChat() {
        string? nomeChat = null;

        lock (lockStato) {
            if (chatAperta != null) {
                nomeChat = chatAperta.name;

                if (!chatAperta.is_private) chatAperta.members.Remove(sender);

                chatAperta = null;
            }
        }

        if (nomeChat == null) {
            InviaErrore("Non hai nessuna chat aperta");

            return;
        }

        Invia(new Risposta { type = "esci", name = nomeChat });
    }

    // Controlla se questo client può aprire la chat. Ritorna l'errore, oppure null se può.
    // Va chiamato dentro lock (lockStato).
    private string? ControllaAccesso(Chat chat) {
        if (chat.is_private) {
            if (chat.members.Contains(sender)) return null;

            if (chat.members.Count >= MaxPrivata) {
                return "Chat privata: i due partecipanti ci sono già";
            }

            // Il primo che apre la chat diventa il secondo (e ultimo) partecipante
            chat.members.Add(sender);
            SalvaChat();

            return null;
        }

        // Chi è già dentro può sempre riaprire la chat (anche se è piena) e non va aggiunto due volte
        if (chat.members.Contains(sender)) return null;

        if (chat.members.Count >= MaxPubblica) {
            return "Chat piena: ci sono già " + MaxPubblica + " client";
        }

        chat.members.Add(sender);

        return null;
    }

    private List<ChatInfo> ShowListChat() {
        lock (lockStato) {
            return chats.Select(c => new ChatInfo {
                chat_id = c.chat_id,
                name = c.name,
                is_private = c.is_private
            }).ToList();
        }
    }

    // Cerca per nome oppure per id. Va chiamato dentro lock (lockStato).
    private static Chat? TrovaChat(string name) {
        return chats.FirstOrDefault(c => c.name == name || c.chat_id == name);
    }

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

    private void InviaErrore(string descrizione) {
        Invia(new Risposta { type = "errore", content_message = descrizione });
    }

    private static void InviaA(List<ClientManager> destinatari, Risposta risposta) {
        foreach (ClientManager client in destinatari) {
            try {
                client.Invia(risposta);
            }
            catch (SocketException) { } // quel client è caduto: se ne accorge il suo thread
            catch (ObjectDisposedException) { }
        }
    }

    private static void InviaATutti(Risposta risposta, ClientManager? escluso = null) {
        List<ClientManager> destinatari;
        lock (lockStato) {
            destinatari = clients.Where(c => c != escluso).ToList();
        }

        InviaA(destinatari, risposta);
    }

    private void Chiudi() {
        string? nomeUscito = null;

        lock (lockStato) {
            if (clients.Remove(this)) nomeUscito = sender;

            // Nelle chat pubbliche "members" sono i client presenti: chi si disconnette libera il posto
            foreach (Chat chat in chats.Where(c => !c.is_private)) {
                chat.members.Remove(sender);
            }

            connesso = false;
            chatAperta = null;
        }

        try {
            clientSocket.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }

        clientSocket.Close();
        Console.WriteLine("Connessione chiusa");

        if (nomeUscito != null) {
            InviaATutti(new Risposta { type = "info", content_message = nomeUscito + " è uscito" });
        }
    }
}

public class Messaggio {

    public string? type { get; set; }
    public string? name { get; set; }
    public string? content_message { get; set; }
    public string? sender { get; set; }
    public bool? is_private { get; set; }
    public string? dest { get; set; }
}

// Messaggio che il server manda al client (i campi null non vengono scritti)
public class Risposta {

    public string? type { get; set; }
    public string? name { get; set; }
    public string? sender { get; set; }
    public string? content_message { get; set; }
    public List<ChatInfo>? chats { get; set; }
    public List<MessaggioChat>? messages { get; set; }
    public List<string>? users { get; set; }
    public string? timestamp { get; set; }
}

public class ChatInfo {

    public string chat_id { get; set; } = "";
    public string name { get; set; } = "";
    public bool is_private { get; set; }
}

public class Chat {

    public string chat_id { get; set; } = "";
    public string name { get; set; } = "";
    public bool is_private { get; set; }
    public List<string> members { get; set; } = new List<string>();
    public List<MessaggioChat> messaggi { get; set; } = new List<MessaggioChat>();
}

public class MessaggioChat {

    public string sender { get; set; } = "";
    public string content_message { get; set; } = "";
    public string? timestamp { get; set; } // null per i messaggi salvati prima di questa modifica
}
