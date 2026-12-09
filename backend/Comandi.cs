using System;
using System.Collections.Generic;
using System.Linq;

// Modifiche al server, tenute in un file a parte.
//
// ClientManager e le classi dei messaggi sono "partial": il compilatore le unisce a quelle di Program.cs
// come se fossero un'unica classe. Qui ci sono i comandi nuovi (utenti, privato, esci), i limiti,
// gli avvisi di ingresso/uscita e i campi nuovi dei messaggi.
// In Program.cs ci sono solo le righe che le richiamano, segnate con il commento "modifica: vedi Comandi.cs".
public partial class ClientManager {

    const int MaxContenuto = 500;                 // caratteri massimi di un messaggio di chat o privato
    const int MaxMessaggioBytes = 64 * 1024;      // dimensione massima di un messaggio del protocollo (JSON compreso)
    const int TimeoutInattivita = 10 * 60 * 1000; // ms senza ricevere nulla, poi il client viene disconnesso

    // ---------- Limiti ----------

    // Receive lancia SocketException (TimedOut) allo scadere: DoClient la gestisce e chiude la connessione
    private void ImpostaTimeout() {
        clientSocket.ReceiveTimeout = TimeoutInattivita;
    }

    // Un client che non manda mai il terminatore farebbe crescere "data" all'infinito.
    // Ritorna true se il buffer è troppo grande: RiceviMessaggio ritorna null e DoClient chiude la connessione.
    private bool BufferTroppoGrande() {
        if (data.Length > MaxMessaggioBytes && data.IndexOf(Terminatore) < 0) {
            InviaErrore("Messaggio troppo lungo");

            return true;
        }

        return false;
    }

    // Ritorna true (dopo aver mandato l'errore) se il testo supera MaxContenuto
    private bool MessaggioTroppoLungo(string? testo) {
        if (testo != null && testo.Length > MaxContenuto) {
            InviaErrore("Messaggio troppo lungo: massimo " + MaxContenuto + " caratteri");

            return true;
        }

        return false;
    }

    // ---------- Timestamp ----------

    private static string OraCorrente() {
        return DateTime.Now.ToString("HH:mm:ss");
    }

    // ---------- Avvisi di ingresso e uscita ----------

    private void AvvisaIngresso(string nome) {
        InviaAgliAltri(new Risposta { type = "info", content_message = nome + " è entrato" }, this);
    }

    private static void AvvisaUscita(string nome) {
        InviaATutti(new Risposta { type = "info", content_message = nome + " è uscito" });
    }

    // Come InviaATutti, ma salta un client (quello che ha causato l'avviso)
    private static void InviaAgliAltri(Risposta risposta, ClientManager escluso) {
        List<ClientManager> destinatari;
        lock (lockStato) {
            destinatari = clients.Where(c => c != escluso).ToList();
        }

        InviaA(destinatari, risposta);
    }

    // ---------- Comandi nuovi ----------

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

        if (MessaggioTroppoLungo(contentMessage)) return;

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
}

// ---------- Campi nuovi dei messaggi ----------

public partial class Messaggio {

    public string? dest { get; set; } // destinatario di un messaggio "privato"
}

public partial class Risposta {

    public List<string>? users { get; set; } // risposta a "utenti"
    public string? timestamp { get; set; }   // ora del messaggio, HH:mm:ss
}

public partial class MessaggioChat {

    public string? timestamp { get; set; } // null per i messaggi salvati prima di questa modifica
}
