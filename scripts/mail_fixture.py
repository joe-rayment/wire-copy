#!/usr/bin/env python3
"""Stand-ins for the mail side of "mail in" (workspace-ja1oc), used by shell/gates/probe-mail.mjs.

Wire Copy only signs in over an encrypted connection (port 993, TLS from the first byte), and
the local mail server used for checks (smtp4dev) speaks IMAP in the clear. So:

  mail_fixture.py certs --dir D
      a one-day certificate for "localhost" (cert.pem, key.pem) and bundle.pem = the system's
      trusted certificates plus that one. Pointing SSL_CERT_FILE at bundle.pem makes one app
      run trust it; nothing on the machine is changed.

  mail_fixture.py tls-front --listen 993 --to 1143 --cert D/cert.pem --key D/key.pem
      accepts TLS on --listen and passes the bytes to the plain IMAP server on --to.

  mail_fixture.py tls-front --plain --listen 1145 --to 1143 --log FILE
      the same without TLS, writing to FILE every byte a client sent: a door with no
      encryption, to see what a client is willing to say through it.

  mail_fixture.py send --port 2525 --user NAME --password PW --to ADDR --kind KIND [--title T]
      sends one message through real SMTP (--title gives a newsletter another headline, so
      two of the same kind can be told apart). Kinds:
        forwarded  a newsletter forwarded from Gmail (HTML + text), with everything a real one
                   carries: a hidden preview line, a tracking pixel, "view in browser", the
                   forwarding header, a table layout, a bare link, an unsubscribe footer
        note       a text-only message, lines wrapped at 72 columns
        direct     a second newsletter sent straight from its publisher (HTML only)
        stranger   a message from a sender nobody asked for
        short      a two-sentence message (too short to read aloud)
        deep       HTML with thirty thousand tags opened inside each other and never closed
                   (what a stranger could send to exhaust a reader's stack; the local mail
                   server itself drops a message nested much deeper than this)
      Prints the Message-ID it used.
"""
import argparse
import asyncio
import os
import smtplib
import ssl
import subprocess
import sys
import uuid
from email.message import EmailMessage
from email.utils import formatdate

READER = "Joe Reader <joe@example.test>"

LIGHTHOUSE = [
    "The lamp at Skerry Point was lit for the first time in the autumn of 1854, and it has not missed a night since.",
    "Ships no longer need it. Every vessel that passes carries satellite positioning accurate to a few metres, and the "
    "charts on the bridge redraw themselves as the tide turns. The keepers left in 1987, when the light was automated, "
    "and the cottages beside the tower were sold to a family from the city.",
    "And yet the harbour board voted last month, by eleven to two, to spend most of its maintenance budget on a new "
    "lantern room. The argument that carried the day was not about navigation at all. It was about what a town looks at "
    "when it looks out to sea.",
    "Fishing crews told the board that they still check the light before they check the screen. A beam that sweeps the "
    "water every ten seconds is a clock, a compass and a promise, one of them said, and nothing on a display has ever "
    "felt like a promise.",
    "The engineers were more practical. Electronics fail in ways that are hard to notice, they said, while a dark tower "
    "is noticed by everyone at once. Redundancy that announces its own failure is worth paying for.",
    "So the scaffolding goes up in March. The new lamp will draw a twentieth of the power of the old one and should "
    "last forty years, which is longer than anyone on the board expects to serve.",
]

TIDES = [
    "This week the tide tables did something they do only a few times a decade: the predicted low water at the harbour "
    "mouth fell below the datum the charts are drawn to.",
    "For about forty minutes on Thursday morning the sandbar that pilots have steered around since the nineteenth "
    "century stood clear of the sea, and half the town walked out to stand on it.",
    "The harbourmaster used the time to do what no survey vessel can: she walked the length of the bar with a "
    "measuring staff and a notebook, and found it nearly sixty metres further east than the chart says.",
    "A corrected chart will take a year to issue. Until then a notice goes to every boat that uses the channel, and "
    "the old chart stays on the wall of the harbour office with a pencil line drawn across it by hand.",
    "Nobody was surprised. Sand moves, the harbourmaster said, and the only chart that is ever exactly right is the one "
    "you draw standing on the thing itself.",
]


def _p(text):
    return (
        '<tr><td style="padding:0 24px 16px 24px;font-family:Georgia,serif;font-size:17px;line-height:26px;color:#222">'
        + text + "</td></tr>"
    )


def newsletter_html(title, paragraphs, preview):
    rows = "\n".join(_p(p) for p in paragraphs)
    return f"""<div style="display:none;max-height:0;overflow:hidden;font-size:1px;color:#fff">{preview}&nbsp;&zwnj;&nbsp;&zwnj;&nbsp;&zwnj;&#847;&#847;</div>
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#f4f1ea"><tr><td align="center">
<table role="presentation" width="600" cellpadding="0" cellspacing="0" style="background:#ffffff">
<tr><td style="padding:12px 24px;font-family:Arial,sans-serif;font-size:12px;color:#888" align="right"><a href="https://harbourletters.example/view/8841?utm_source=email">View this email in your browser</a></td></tr>
<tr><td style="padding:8px 24px"><img src="https://harbourletters.example/logo.png" alt="Harbour Letters" width="180"></td></tr>
<tr><td style="padding:8px 24px 16px 24px;font-family:Georgia,serif"><h1 style="font-size:28px;margin:0">{title}</h1></td></tr>
{rows}
<tr><td style="padding:0 24px 16px 24px;font-family:Georgia,serif;font-size:17px">The board's papers are public: <a href="https://harbourboard.example/minutes/2026-11">https://harbourboard.example/minutes/2026-11</a></td></tr>
<tr><td style="padding:24px;font-family:Arial,sans-serif;font-size:12px;color:#888;border-top:1px solid #ddd">
<p>You are receiving this because you subscribed to Harbour Letters.</p>
<p><a href="https://harbourletters.example/unsub?u=1">Unsubscribe</a> · <a href="https://harbourletters.example/prefs">Manage your preferences</a></p>
<p>Harbour Letters Ltd, 4 Quay Street. All rights reserved.</p>
</td></tr>
</table></td></tr></table>
<img src="https://track.harbourletters.example/o/8841.gif" width="1" height="1" alt="">"""


def message(kind, title=None):
    m = EmailMessage()
    m["Date"] = formatdate(localtime=True)
    m["Message-ID"] = f"<{kind}-{uuid.uuid4().hex[:12]}@example.test>"
    if kind == "forwarded":
        title = title or "The Long Read: Why Lighthouses Still Matter"
        m["From"] = READER
        m["Subject"] = "Fwd: " + title
        inner = newsletter_html(title, LIGHTHOUSE, "A town votes to keep a light no ship needs.")
        header_text = (
            "---------- Forwarded message ---------\n"
            "From: Harbour Letters <letters@harbourletters.example>\n"
            "Date: Tue, Dec 8, 2026 at 7:02 AM\n"
            f"Subject: {title}\n"
            "To: <joe@example.test>\n\n\n"
        )
        m.set_content(header_text + title + "\n\n" + "\n\n".join(LIGHTHOUSE)
                      + "\n\nUnsubscribe: https://harbourletters.example/unsub?u=1\n")
        m.add_alternative(
            '<div dir="ltr"><br><br><div class="gmail_quote gmail_quote_container">'
            '<div dir="ltr" class="gmail_attr">---------- Forwarded message ---------<br>'
            'From: <strong class="gmail_sendername" dir="auto">Harbour Letters</strong> '
            '<span dir="auto">&lt;<a href="mailto:letters@harbourletters.example">letters@harbourletters.example</a>&gt;</span><br>'
            "Date: Tue, Dec 8, 2026 at 7:02 AM<br>"
            f"Subject: {title}<br>"
            'To:  &lt;<a href="mailto:joe@example.test">joe@example.test</a>&gt;<br></div><br><br>'
            + inner + "</div></div>",
            subtype="html",
        )
    elif kind == "direct":
        title = title or "The Sandbar Moved"
        m["From"] = "Tide Notes <notes@tidenotes.example>"
        m["Subject"] = title
        m.set_content(newsletter_html(title, TIDES, "Sixty metres east of where the chart says."), subtype="html")
    elif kind == "note":
        m["From"] = READER
        m["Subject"] = "Notes from the harbour meeting"
        body = (
            "I went to the harbour board meeting on Tuesday so that nobody else had to, and these are the things\n"
            "worth remembering from it.\n\n"
            "First, the dredging contract is delayed again. The contractor says the weather window closed early\n"
            "this year and nothing can start before the spring tides are over, which pushes the work to April at\n"
            "the earliest. The fishing boats will have to keep using the north channel until then.\n\n"
            "Second, the lifeboat station wants a second slipway. They have the money from the summer appeal and\n"
            "they only need the board to agree on where it goes. Two members want it beside the old one and the\n"
            "rest would rather it faced the open water, so that vote was put off to next month.\n\n"
            "Third, and this is the part I would read twice, mooring fees stay exactly where they are for another\n"
            "year. That was the item everyone came for, and it took less than a minute.\n"
        )
        m.set_content(body)
    elif kind == "stranger":
        m["From"] = "Deals Daily <offers@deals.example>"
        m["Subject"] = "You have been selected"
        m.set_content("Click here to claim. " * 40)
    elif kind == "short":
        m["From"] = READER
        m["Subject"] = "Lunch on Friday?"
        m.set_content("Are you free on Friday? The place by the quay has the soup back on.\n")
    elif kind == "deep":
        m["From"] = READER
        m["Subject"] = "Nested thirty thousand deep"
        m.set_content("<html><body>" + "<div>" * 30000 + "The words at the bottom of the pit.", subtype="html")
    else:
        raise SystemExit(f"unknown kind: {kind}")
    return m


def send(args):
    m = message(args.kind, args.title)
    m["To"] = args.to
    with smtplib.SMTP("127.0.0.1", args.port, timeout=15) as s:
        s.ehlo()
        s.login(args.user, args.password)
        s.send_message(m)
    print(m["Message-ID"])


def certs(args):
    os.makedirs(args.dir, exist_ok=True)
    cert, key = os.path.join(args.dir, "cert.pem"), os.path.join(args.dir, "key.pem")
    subprocess.run(
        ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", key, "-out", cert, "-days", "1",
         "-subj", "/CN=localhost", "-addext", "subjectAltName=DNS:localhost",
         "-addext", "basicConstraints=critical,CA:TRUE"],
        check=True, capture_output=True)
    system = next((p for p in ("/etc/ssl/certs/ca-certificates.crt", "/etc/pki/tls/certs/ca-bundle.crt", "/etc/ssl/cert.pem")
                   if os.path.exists(p)), None)
    with open(os.path.join(args.dir, "bundle.pem"), "w") as out:
        if system:
            out.write(open(system).read())
            out.write("\n")
        out.write(open(cert).read())
    print(args.dir)


async def _pipe(reader, writer, log=None):
    try:
        while data := await reader.read(65536):
            if log:
                with open(log, "ab") as out:
                    out.write(data)
            writer.write(data)
            await writer.drain()
    except (ConnectionError, ssl.SSLError, asyncio.CancelledError):
        pass
    finally:
        try:
            writer.close()
        except Exception:  # the other side is already gone
            pass


async def tls_front(args):
    context = None
    if not args.plain:
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(args.cert, args.key)

    async def handle(client_reader, client_writer):
        if args.log:
            with open(args.log, "ab") as out:
                out.write(b"# connection\r\n")
        try:
            server_reader, server_writer = await asyncio.open_connection("127.0.0.1", args.to)
        except OSError:
            client_writer.close()
            return
        await asyncio.gather(_pipe(client_reader, server_writer, args.log), _pipe(server_reader, client_writer))

    server = await asyncio.start_server(handle, "127.0.0.1", args.listen, ssl=context)
    print(f"tls-front: 127.0.0.1:{args.listen} ({'plain' if args.plain else 'TLS'}) -> 127.0.0.1:{args.to}", flush=True)
    async with server:
        await server.serve_forever()


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)
    c = sub.add_parser("certs")
    c.add_argument("--dir", required=True)
    t = sub.add_parser("tls-front")
    t.add_argument("--listen", type=int, required=True)
    t.add_argument("--to", type=int, required=True)
    t.add_argument("--cert")
    t.add_argument("--key")
    t.add_argument("--plain", action="store_true")
    t.add_argument("--log")
    s = sub.add_parser("send")
    s.add_argument("--port", type=int, required=True)
    s.add_argument("--user", required=True)
    s.add_argument("--password", required=True)
    s.add_argument("--to", required=True)
    s.add_argument("--kind", required=True)
    s.add_argument("--title")
    args = parser.parse_args()
    if args.command == "certs":
        certs(args)
    elif args.command == "send":
        send(args)
    else:
        try:
            asyncio.run(tls_front(args))
        except KeyboardInterrupt:
            sys.exit(0)


if __name__ == "__main__":
    main()
