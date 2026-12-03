"""Client da terminale: solo socket TCP + thread, senza Flask.

Serve per capire il protocollo (e per provare il server) senza passare dal browser.

Uso:   python client/console_client.py [ip] [porta]

Comandi:
    /crea <nome> [privata]   crea una chat (pubblica, oppure privata a 2)
    /apri <nome>             apre una chat e mostra lo storico
    /utenti                  elenco dei client connessi
    /pm <utente> <testo>     messaggio privato a un utente
    /esci                    lascia la chat aperta
    /quit                    chiude la connessione
    altro testo              messaggio nella chat aperta
"""

import json
import socket
import sys
import threading

TERMINATORE = b"\n\n\n"  # uguale a quello del server C#


class Connessione:
    """Una socket TCP che manda e riceve messaggi JSON separati da TERMINATORE."""

    def __init__(self, ip, porta):
        self.sock = socket.create_connection((ip, porta), timeout=5)
        self.sock.settimeout(None)  # dopo la connect la lettura è bloccante
        self.buffer = b""

    def invia(self, oggetto):
        # sendall ripete send finché non ha mandato tutti i byte
        self.sock.sendall(json.dumps(oggetto).encode("utf-8") + TERMINATORE)

    def ricevi(self):
        """Ritorna il prossimo messaggio (dict), oppure None se il server ha chiuso."""
        # TCP è uno stream: una recv può contenere mezzo messaggio o più messaggi insieme.
        # Si legge finché nel buffer c'è un messaggio completo.
        while TERMINATORE not in self.buffer:
            dati = self.sock.recv(2048)

            if not dati:  # recv ritorna b"" quando l'altro lato ha chiuso
                return None

            self.buffer += dati

        riga, self.buffer = self.buffer.split(TERMINATORE, 1)

        return json.loads(riga.decode("utf-8"))

    def chiudi(self):
        try:
            self.sock.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass

        self.sock.close()


def mostra(msg):
    tipo = msg.get("type")

    if tipo == "connessione":
        nomi = [c["name"] + (" (privata)" if c["is_private"] else "") for c in msg.get("chats", [])]
        print("[connesso] chat disponibili:", ", ".join(nomi) or "nessuna")
    elif tipo == "crea":
        print("[chat creata]", msg.get("name"))
    elif tipo == "messaggi" and "messages" in msg:
        print(f"--- chat '{msg['name']}' aperta ---")

        for m in msg["messages"]:
            print(f"  [{m.get('timestamp', '--')}] {m['sender']}: {m['content_message']}")
    elif tipo == "messaggi":
        print(f"[{msg.get('timestamp', '--')}] {msg['sender']}: {msg['content_message']}")
    elif tipo == "utenti":
        print("[utenti connessi]", ", ".join(msg.get("users", [])))
    elif tipo == "privato":
        if "name" in msg:  # conferma per il mittente
            print(f"[privato a {msg['name']}] {msg['content_message']}")
        else:
            print(f"[privato da {msg['sender']}] {msg['content_message']}")
    elif tipo == "info":
        print("[info]", msg.get("content_message"))
    elif tipo == "esci":
        print(f"[uscito dalla chat '{msg.get('name')}']")
    elif tipo == "errore":
        print("[errore]", msg.get("content_message"))
    elif tipo == "chiusura":
        print("[il server ha chiuso la connessione]")
    else:
        print("[?]", msg)


def thread_ricezione(conn):
    while True:
        try:
            msg = conn.ricevi()
        except OSError:
            break

        if msg is None:
            print("[connessione chiusa]")
            break

        mostra(msg)


def main():
    ip = sys.argv[1] if len(sys.argv) > 1 else "127.0.0.1"
    porta = int(sys.argv[2]) if len(sys.argv) > 2 else 5000

    conn = Connessione(ip, porta)
    threading.Thread(target=thread_ricezione, args=(conn,), daemon=True).start()

    nome = input("Nome utente: ").strip()
    conn.invia({"type": "connessione", "sender": nome})

    chat_aperta = None

    try:
        while True:
            riga = input().strip()

            if not riga:
                continue

            if riga == "/quit":
                conn.invia({"type": "chiusura"})
                break
            elif riga.startswith("/crea "):
                parti = riga.split()
                conn.invia({"type": "crea", "name": parti[1], "is_private": "privata" in parti[2:]})
            elif riga.startswith("/apri "):
                chat_aperta = riga[len("/apri "):].strip()
                conn.invia({"type": "messaggi", "name": chat_aperta})
            elif riga == "/utenti":
                conn.invia({"type": "utenti"})
            elif riga.startswith("/pm "):
                parti = riga.split(" ", 2)

                if len(parti) < 3:
                    print("uso: /pm <utente> <testo>")
                    continue

                conn.invia({"type": "privato", "dest": parti[1], "content_message": parti[2]})
            elif riga == "/esci":
                conn.invia({"type": "esci"})
                chat_aperta = None
            elif chat_aperta is None:
                print("Apri prima una chat con /apri <nome>")
            else:
                conn.invia({"type": "messaggi", "name": chat_aperta, "content_message": riga})
    except (EOFError, KeyboardInterrupt):
        pass
    finally:
        conn.chiudi()


if __name__ == "__main__":
    main()
