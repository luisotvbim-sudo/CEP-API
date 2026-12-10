"""Offline Monday/Pontomais responses for the API's current readers."""
import json
import os
import ssl
import sys
from datetime import datetime, timedelta, time, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlparse
from zoneinfo import ZoneInfo

TZ = ZoneInfo("America/Sao_Paulo")
BOARD = "9920862624"
COLUMN = "profissional"


def people():
    # A request sees the latest edited scenario file; no restart is needed.
    with open("/app/scenarios.json", encoding="utf-8") as source:
        return json.load(source)["people"]


def weekdays():
    today = datetime.now(TZ).date()
    return [today - timedelta(days=n) for n in range(90, -1, -1)
            if (today - timedelta(days=n)).weekday() < 5]


def fields(person, day):
    days = weekdays()
    today = datetime.now(TZ).date()
    previous = [d for d in days if d < today]
    key = "0" if day == today else str(previous.index(day) - len(previous))
    return {**person, **person.get("overrides", {}).get(key, {})}


def monday_item(person, day):
    values = fields(person, day)
    minutes = values.get("monday_minutes")
    if minutes is None:
        return None
    start = datetime.combine(day, time(9), TZ)
    running = bool(values.get("timer_running"))
    end = None if running else start + timedelta(minutes=minutes)
    item_id = f"{person['id']}{day:%Y%m%d}"
    return {
        "id": item_id, "name": f"Atividade ficticia {person['name']}",
        "url": f"https://exemplo.test/tarefas/{item_id}", "board": {"id": BOARD},
        "subitems": [], "column_values": [
            {"id": COLUMN, "persons_and_teams": [{"id": person["id"], "kind": "person"}]},
            {"id": "tempo", "running": running,
             "started_at": start.astimezone(timezone.utc).isoformat() if running else None,
             "history": [{"id": f"h{item_id}", "status": "active",
                          "started_at": start.astimezone(timezone.utc).isoformat(),
                          "ended_at": end.astimezone(timezone.utc).isoformat() if end else None,
                          "started_user_id": person["id"]}]}
        ]
    }


def monday(body):
    query = body.get("query", "")
    variables = body.get("variables") or {}
    roster = people()
    if "users(status:" in query:
        page = int(variables.get("page", 1))
        users = [{"id": p["id"], "name": p["name"], "email": p["email"]} for p in roster]
        return {"data": {"users": users[(page-1)*100:page*100]}}
    if "columns { id title type settings }" in query:
        return {"data": {"boards": [{"id": BOARD, "hierarchy_type": "multi_level",
                                     "columns": [{"id": COLUMN, "title": "Profissional", "type": "people", "settings": "{}"}]}]}}
    directory = "professionalColumn" in variables or str(variables.get("cursor", "")).startswith("d:")
    if directory:
        items = [{"column_values": [{"id": COLUMN, "persons_and_teams": [{"id": p["id"], "kind": "person"}]}]}
                 for p in roster]
        limit, kind = 500, "d"
    else:
        selected = {str(value).removeprefix("person-") for value in variables.get("people", [])}
        items = [item for p in roster if not selected or p["id"] in selected
                 for day in weekdays() if (item := monday_item(p, day)) is not None]
        limit, kind = 50, "t"
    cursor = variables.get("cursor")
    offset = int(cursor.split(":")[1]) if cursor else 0
    page_items = items[offset:offset + limit]
    next_cursor = f"{kind}:{offset + limit}" if offset + limit < len(items) else None
    payload = {"cursor": next_cursor, "items": page_items}
    if cursor:
        return {"data": {"next_items_page": payload}}
    return {"data": {"boards": [{"id": BOARD, "items_page": payload}]}}


def vr(body, path):
    report = body.get("report") or {}
    employee = next((p for p in people() if p.get("vr_id") == str(report.get("employee_id"))), None)
    if employee is None:
        return {"data": []}
    start = datetime.fromisoformat(report["start_date"]).date()
    end = datetime.fromisoformat(report["end_date"]).date()
    today = datetime.now(TZ).date()
    rows = []
    for day in weekdays():
        if not start <= day <= end:
            continue
        values = fields(employee, day)
        minutes = values.get("vr_minutes")
        if minutes is None:
            continue
        if path.endswith("/work_days"):
            # Today is deliberately absent: the API must use its time_cards fallback.
            if day == today:
                continue
            rows.append({"date": day.isoformat(), "total_time": f"{minutes//60:02}:{minutes%60:02}",
                         "time_cards": ["09:00:00", f"{9+minutes//60:02}:{minutes%60:02}:00"]})
        else:
            rows.extend([{"date": day.isoformat(), "time": "09:00:00", "time_card_index": "1ª Entrada"},
                         {"date": day.isoformat(), "time": f"{9+minutes//60:02}:{minutes%60:02}:00",
                          "time_card_index": "1ª Saída"}])
    return {"data": [{"data": rows}]}


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def read_body(self):
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            chunks = []
            while True:
                size = int(self.rfile.readline().split(b";", 1)[0], 16)
                if size == 0:
                    while self.rfile.readline().strip():
                        pass
                    break
                chunks.append(self.rfile.read(size))
                self.rfile.read(2)
            return b"".join(chunks)
        return self.rfile.read(int(self.headers.get("Content-Length", "0")))

    def respond(self, code, body):
        payload = json.dumps(body, ensure_ascii=False).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def do_GET(self):
        path = urlparse(self.path).path
        if path == "/healthz":
            self.respond(200, {"ok": True})
        elif path == "/external_api/v1/employees":
            self.respond(200, {"employees": [
                {"id": p["vr_id"], "first_name": p["name"].split()[0],
                 "last_name": " ".join(p["name"].split()[1:]), "email": p["email"], "active": True}
                for p in people() if p.get("vr_id")]})
        else:
            self.respond(404, {"error": "unknown_path"})

    def do_POST(self):
        path = urlparse(self.path).path
        try:
            body = json.loads(self.read_body())
            if path == "/v2":
                result = monday(body)
            elif path in ("/external_api/v1/reports/work_days", "/external_api/v1/reports/time_cards"):
                result = vr(body, path)
            else:
                return self.respond(404, {"error": "unknown_path"})
            self.respond(200, result)
        except (ValueError, KeyError, IndexError) as error:
            print(f"Invalid fake-source request on {path}: {type(error).__name__}: {error}", file=sys.stderr, flush=True)
            self.respond(400, {"error": "invalid_scenario_or_request", "detail": str(error)})


if __name__ == "__main__":
    server = ThreadingHTTPServer(("0.0.0.0", 8443), Handler)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain("/run/certs/local.crt", "/run/certs/local.key")
    server.socket = context.wrap_socket(server.socket, server_side=True)
    server.serve_forever()
