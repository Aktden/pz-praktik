"""Проверка двух решений через HTTP. Проводить на учебных данных."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from html.parser import HTMLParser
from http.cookiejar import CookieJar
from threading import Barrier
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import build_opener, HTTPCookieProcessor, HTTPRedirectHandler

BASE = "http://127.0.0.1:8080"

class Forms(HTMLParser):
    def __init__(self):
        super().__init__()
        self.fields = {}
        self.forms = {}

    def handle_starttag(self, tag, attrs):
        if tag == "form":
            self.fields = {}
        if tag == "input":
            attr = dict(attrs)
            self.fields[attr.get("name")] = attr.get("value")

    def handle_endtag(self, tag):
        if tag == "form" and "id" in self.fields:
            self.forms[self.fields["id"]] = self.fields

class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None

parser = argparse.ArgumentParser(description="Сохранит один вердикт «Отклонить» по указанной жалобе.")
parser.add_argument("id", help="Номер открытой жалобы, например Ж-105")
args = parser.parse_args()
client = build_opener(HTTPCookieProcessor(CookieJar()), NoRedirect())
forms = Forms()
with client.open(BASE+"/queue", timeout=10) as page:
    forms.feed(page.read().decode())
if args.id not in forms.forms:
    raise SystemExit("Жалоба отсутствует в очереди. Укажите другой номер.")
start = Barrier(2)

def send(mod):
    fields = dict(forms.forms[args.id], moderator=mod, choice="Отклонить")
    start.wait(timeout=10)
    try:
        with client.open(BASE+"/decide", urlencode(fields).encode(), timeout=12) as res:
            return res.status
    except HTTPError as exc:
        return exc.code

with ThreadPoolExecutor(2) as workers:
    codes = list(workers.map(send, ["М-1","М-2"]))
print(args.id, "М-1:", codes[0], "М-2:", codes[1])
if sorted(codes) != [302,409]:
    raise SystemExit("Неожиданные коды. Проверьте журнал и состояние базы.")
print("Сохранено одно решение. Проверьте таблицу verdicts по инструкции в README.")
