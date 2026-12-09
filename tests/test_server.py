"""Prove del server C# via socket TCP vere (nessuna libreria da installare).

1. Avvia il server:   cd backend && dotnet run
2. Lancia le prove:   python tests/test_server.py [ip] [porta]

Ogni prova usa nomi casuali, quindi si può rilanciare senza riavviare il server.
"""

import os
import sys
import time
import uuid

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "client"))

from console_client import TERMINATORE, Connessione  # noqa: E402

IP = sys.argv[1] if len(sys.argv) > 1 else "127.0.0.1"
PORTA = int(sys.argv[2]) if len(sys.argv) > 2 else 5000
TIMEOUT = 3


def nome(prefisso):
    return f"{prefisso}-{uuid.uuid4().hex[:6]}"


def nuovo_client(prefisso="u"):
    """Apre una connessione e fa il login. Ritorna (connessione, nome)."""
    conn = Connessione(IP, PORTA)
    conn.sock.settimeout(TIMEOUT)
    n = nome(prefisso)
    conn.invia({"type": "connessione", "sender": n})
    risposta = attendi(conn, "connessione")
    assert "chats" in risposta
    return conn, n


def attendi(conn, tipo):
    """Legge messaggi fino a trovare quello del tipo cercato (gli altri vengono scartati)."""
    while True:
        msg = conn.ricevi()
        assert msg is not None, f"connessione chiusa mentre aspettavo '{tipo}'"
        if msg["type"] == tipo:
            return msg


def attendi_info(conn, nome_utente, parola):
    """Aspetta l'avviso 'info' che parla di nome_utente (ignora quelli di altri client rimasti dalle prove precedenti)."""
    while True:
        info = attendi(conn, "info")
        if nome_utente in info["content_message"]:
            assert parola in info["content_message"]
            return info


def risposta_a(conn, richiesta, tipo):
    conn.invia(richiesta)
    return attendi(conn, tipo)


def apri_chat(conn, nome_chat):
    return risposta_a(conn, {"type": "messaggi", "name": nome_chat}, "messaggi")


def prova_connessione():
    conn = Connessione(IP, PORTA)
    conn.sock.settimeout(TIMEOUT)
    # prima della connessione i comandi sono rifiutati
    errore = risposta_a(conn, {"type": "utenti"}, "errore")
    assert "connessione" in errore["content_message"].lower()

    a, nome_a = nuovo_client("dup")
    doppio = Connessione(IP, PORTA)
    doppio.sock.settimeout(TIMEOUT)
    errore = risposta_a(doppio, {"type": "connessione", "sender": nome_a}, "errore")
    assert "già in uso" in errore["content_message"]

    for c in (conn, doppio, a):
        c.chiudi()


def prova_utenti_e_info():
    a, nome_a = nuovo_client("a")
    b, nome_b = nuovo_client("b")

    attendi_info(a, nome_b, "entrato")  # a viene avvisato che b è entrato

    utenti = risposta_a(a, {"type": "utenti"}, "utenti")["users"]
    assert nome_a in utenti and nome_b in utenti

    b.chiudi()
    attendi_info(a, nome_b, "uscito")
    a.chiudi()


def prova_privato():
    a, nome_a = nuovo_client("a")
    b, nome_b = nuovo_client("b")

    a.invia({"type": "privato", "dest": nome_b, "content_message": "ciao b"})
    ricevuto = attendi(b, "privato")
    assert ricevuto["sender"] == nome_a and ricevuto["content_message"] == "ciao b"
    conferma = attendi(a, "privato")
    assert conferma["name"] == nome_b

    errore = risposta_a(a, {"type": "privato", "dest": "nessuno-" + nome("x"), "content_message": "x"}, "errore")
    assert "non connesso" in errore["content_message"]
    errore = risposta_a(a, {"type": "privato", "dest": nome_a, "content_message": "x"}, "errore")
    assert "te stesso" in errore["content_message"]

    a.chiudi()
    b.chiudi()


def prova_chat_e_timestamp():
    a, _ = nuovo_client("a")
    b, _ = nuovo_client("b")
    chat = nome("chat")

    a.invia({"type": "crea", "name": chat, "is_private": False})
    attendi(a, "crea")
    attendi(b, "crea")  # la creazione arriva a tutti i client connessi

    apri_chat(a, chat)
    apri_chat(b, chat)

    a.invia({"type": "messaggi", "name": chat, "content_message": "ciao a tutti"})
    for c in (a, b):
        msg = attendi(c, "messaggi")
        assert msg["content_message"] == "ciao a tutti"
        assert len(msg["timestamp"]) == 8 and msg["timestamp"][2] == ":"  # HH:mm:ss

    storico = apri_chat(a, chat)["messages"]
    assert storico[-1]["content_message"] == "ciao a tutti" and "timestamp" in storico[-1]

    # limite di 500 caratteri
    errore = risposta_a(a, {"type": "messaggi", "name": chat, "content_message": "x" * 501}, "errore")
    assert "troppo lungo" in errore["content_message"]

    a.chiudi()
    b.chiudi()


def prova_riapertura_chat_pubblica():
    """Bug corretto: riaprire una chat pubblica non deve riempirla."""
    a, _ = nuovo_client("a")
    chat = nome("chat")
    a.invia({"type": "crea", "name": chat})
    attendi(a, "crea")

    for _ in range(MAX_PUBBLICA + 2):
        apri_chat(a, chat)  # se c'è il bug, prima o poi risponde "Chat piena" e apri_chat fallisce

    a.chiudi()


MAX_PUBBLICA = 5


def prova_chat_piena_e_posto_liberato():
    creatore, _ = nuovo_client("c")
    chat = nome("chat")
    creatore.invia({"type": "crea", "name": chat})
    attendi(creatore, "crea")

    client = []
    for _ in range(MAX_PUBBLICA - 1):  # insieme al creatore (già dentro) arrivano a 5
        c, _ = nuovo_client("p")
        apri_chat(c, chat)
        client.append(c)

    sesto, _ = nuovo_client("p")
    errore = risposta_a(sesto, {"type": "messaggi", "name": chat}, "errore")
    assert "piena" in errore["content_message"].lower()

    client[0].chiudi()  # si disconnette: il posto si libera
    time.sleep(0.5)
    apri_chat(sesto, chat)  # ora entra

    for c in client[1:] + [sesto, creatore]:
        c.chiudi()


def prova_chat_privata():
    a, _ = nuovo_client("a")
    b, _ = nuovo_client("b")
    c, _ = nuovo_client("c")
    chat = nome("priv")

    a.invia({"type": "crea", "name": chat, "is_private": True})
    attendi(a, "crea")
    apri_chat(b, chat)  # il primo che apre diventa il secondo partecipante
    errore = risposta_a(c, {"type": "messaggi", "name": chat}, "errore")
    assert "già" in errore["content_message"]

    for x in (a, b, c):
        x.chiudi()


def prova_esci():
    a, _ = nuovo_client("a")
    chat = nome("chat")
    a.invia({"type": "crea", "name": chat})
    attendi(a, "crea")

    errore = risposta_a(a, {"type": "esci"}, "errore")  # nessuna chat aperta
    assert "nessuna chat" in errore["content_message"].lower()

    apri_chat(a, chat)
    assert risposta_a(a, {"type": "esci"}, "esci")["name"] == chat
    errore = risposta_a(a, {"type": "messaggi", "name": chat, "content_message": "x"}, "errore")
    assert "aprire la chat" in errore["content_message"]
    a.chiudi()


def prova_framing_tcp():
    """TCP è uno stream: i messaggi possono arrivare spezzati o attaccati."""
    conn = Connessione(IP, PORTA)
    conn.sock.settimeout(TIMEOUT)
    n = nome("f")

    # un messaggio spezzato in due pezzi, con una pausa in mezzo
    testo = ('{"type": "connessione", "sender": "%s"}' % n).encode()
    conn.sock.sendall(testo[:10])
    time.sleep(0.3)
    conn.sock.sendall(testo[10:] + TERMINATORE)
    attendi(conn, "connessione")

    # due messaggi in un solo invio
    conn.sock.sendall(b'{"type": "utenti"}' + TERMINATORE + b'{"type": "utenti"}' + TERMINATORE)
    attendi(conn, "utenti")
    attendi(conn, "utenti")

    # JSON non valido e type sconosciuto non chiudono la connessione
    conn.sock.sendall(b"non sono json" + TERMINATORE)
    assert "json" in attendi(conn, "errore")["content_message"].lower()
    conn.sock.sendall(b'{"type": "boh"}' + TERMINATORE)
    assert "sconosciuto" in attendi(conn, "errore")["content_message"].lower()
    conn.chiudi()


def prova_messaggio_enorme():
    """Un client che manda tanti dati senza terminatore viene disconnesso."""
    conn = Connessione(IP, PORTA)
    conn.sock.settimeout(TIMEOUT)
    conn.sock.sendall(b"x" * (70 * 1024))

    # Il server manda "Messaggio troppo lungo" e chiude. Se nel suo buffer restano dati non letti,
    # close() fa partire un RST e il client può vedere ConnectionResetError al posto dell'errore:
    # in entrambi i casi la connessione deve finire.
    chiusa = False
    try:
        while True:
            msg = conn.ricevi()

            if msg is None:
                chiusa = True
                break

            assert msg["type"] == "errore" and "troppo lungo" in msg["content_message"].lower()
    except ConnectionResetError:
        chiusa = True

    assert chiusa, "il server doveva chiudere la connessione"
    conn.chiudi()


PROVE = [
    prova_connessione,
    prova_utenti_e_info,
    prova_privato,
    prova_chat_e_timestamp,
    prova_riapertura_chat_pubblica,
    prova_chat_piena_e_posto_liberato,
    prova_chat_privata,
    prova_esci,
    prova_framing_tcp,
    prova_messaggio_enorme,
]

if __name__ == "__main__":
    falliti = 0

    for prova in PROVE:
        try:
            prova()
            print("OK    ", prova.__name__)
        except Exception as e:  # noqa: BLE001
            falliti += 1
            print("FALLITA", prova.__name__, "->", repr(e))

    print(f"\n{len(PROVE) - falliti}/{len(PROVE)} prove superate")
    sys.exit(1 if falliti else 0)
