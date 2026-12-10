"""Offline Monday/Pontomais responses for the API's current readers."""
import json
import hashlib
import os
import ssl
import sys
from datetime import date, datetime, timedelta, time, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlparse
from zoneinfo import ZoneInfo

TZ = ZoneInfo("America/Sao_Paulo")
BOARD = "9920862624"
COLUMN = "profissional"
ITEM_CACHE = {}
PROJECTS = (
    "Projeto hidrossanitário – Ed. Savassi", "Compatibilização BIM – Centro Empresarial",
    "Projeto elétrico – Hospital Pampulha", "Reunião de coordenação – Complexo Lourdes",
    "Revisão de pranchas – Residencial Serra", "Modelagem Revit – Torre Funcionários",
    "Detalhamento estrutural – Escola Barreiro", "Levantamento técnico – Retrofit Floresta",
    "Memorial descritivo – Galpão Contagem", "Análise de interferências – Ed. Mangabeiras",
    "Projeto de climatização – Sede Anchieta", "Coordenação de disciplinas – Campus BH",
)
with Path(__file__).with_name("holidays-bh.json").open(encoding="utf-8") as source:
    HOLIDAYS = {date.fromisoformat(value) for value in json.load(source)}


def people():
    # A request sees the latest edited scenario file; no restart is needed.
    with Path(__file__).with_name("scenarios.json").open(encoding="utf-8") as source:
        return json.load(source)


def weekdays():
    today = datetime.now(TZ).date()
    days = []
    candidate = today - timedelta(days=1)
    while len(days) < 90:
        if candidate.weekday() < 5 and candidate not in HOLIDAYS:
            days.append(candidate)
        candidate -= timedelta(days=1)
    days.reverse()
    if today.weekday() < 5 and today not in HOLIDAYS:
        days.append(today)
    return days


def draw(seed, person, day, tag, limit):
    value = f"{seed}:{person['id']}:{day.isoformat()}:{tag}".encode()
    return int.from_bytes(hashlib.blake2s(value, digest_size=8).digest(), "big") % limit


def fields(person, day, seed):
    profile = person["profile"]
    if profile == "ferias":
        # A contiguous 5–10 business-day block in each 65-business-day cycle.
        origin = date(2026, 1, 5).toordinal()
        week = (day.toordinal() - origin) // 7
        cycle = (week + int(person["id"]) % 7) % 13
        if cycle < 2 and (cycle == 0 or int(person["id"]) % 2 == 0):
            return {"monday_minutes": None, "vr_minutes": None}
    if profile.startswith("pj_"):
        if profile == "pj_dias_mortos" and draw(seed, person, day, "off", 5) == 0:
            return {"monday_minutes": None, "vr_minutes": None}
        minutes = 480 if profile == "pj_regular" else (360 if draw(seed, person, day, "hours", 2) == 0 else 600)
        return {"monday_minutes": minutes, "vr_minutes": None}
    vr = 480 + draw(seed, person, day, "vr", 61) - 30
    if profile == "hora_extra":
        vr = 540 + draw(seed, person, day, "overtime", 61)
    monday = vr + draw(seed, person, day, "delta", 21) - 10
    if profile == "esquece_monday" and draw(seed, person, day, "missing", 5) < 2:
        monday -= 150 + draw(seed, person, day, "short", 61)
    if profile == "excesso_monday" and draw(seed, person, day, "excess", 5) < 4:
        monday += 90 + draw(seed, person, day, "long", 31)
    if profile == "falta_ponto" and draw(seed, person, day, "absent", 10) == 0:
        vr = None
    return {"monday_minutes": monday, "vr_minutes": vr}


def clock_text(minutes):
    return f"{minutes//60:02}:{minutes%60:02}:00"


def punch_times(person, day, seed, minutes):
    arrival = 8 * 60 + 35 + draw(seed, person, day, "arrival", 51)
    lunch = 12 * 60 + draw(seed, person, day, "lunch", 36)
    break_minutes = 50 + draw(seed, person, day, "break", 21)
    morning = lunch - arrival
    return [clock_text(value) for value in (arrival, lunch, lunch + break_minutes,
                                             lunch + break_minutes + minutes - morning)]


def monday_items(person, day, seed):
    minutes = fields(person, day, seed)["monday_minutes"]
    if minutes is None:
        return []
    count = 2 + draw(seed, person, day, "tasks", 5)
    weights = [1 + draw(seed, person, day, f"weight:{n}", 5) for n in range(count)]
    remaining = minutes
    start = datetime.combine(day, time(8, 45), TZ) + timedelta(minutes=draw(seed, person, day, "start", 31))
    items = []
    current = datetime.now(TZ)
    for n in range(count):
        duration = remaining if n == count - 1 else max(20, minutes * weights[n] // sum(weights))
        remaining -= duration
        if start.hour < 13 and (start + timedelta(minutes=duration)).hour >= 13:
            start = max(start, datetime.combine(day, time(13), TZ))
        end = start + timedelta(minutes=duration)
        if day == current.date():
            if start >= current:
                break
            end = min(end, current)
        item_id = f"{person['id']}{day:%Y%m%d}{n+1}"
        items.append({
            "id": item_id, "name": PROJECTS[draw(seed, person, day, f"project:{n}", len(PROJECTS))],
            "url": f"https://exemplo.test/tarefas/{item_id}", "board": {"id": BOARD},
            "subitems": [], "column_values": [
                {"id": COLUMN, "persons_and_teams": [{"id": person["id"], "kind": "person"}]},
                {"id": "tempo", "running": False, "started_at": None,
                 "history": [{"id": f"h{item_id}", "status": "active",
                              "started_at": start.astimezone(timezone.utc).isoformat(),
                              "ended_at": end.astimezone(timezone.utc).isoformat(),
                              "started_user_id": person["id"]}]}
            ]
        })
        start = end + timedelta(minutes=3 + draw(seed, person, day, f"gap:{n}", 8))
        if day == current.date() and end >= current:
            break
    return items


def all_monday_items(roster, seed, selected):
    instant = datetime.now(TZ)
    key = (os.stat("/app/scenarios.json").st_mtime_ns, instant.date(),
           instant.hour, instant.minute, tuple(sorted(selected)))
    if key not in ITEM_CACHE:
        ITEM_CACHE.clear()
        days = weekdays()
        ITEM_CACHE[key] = [item for p in roster if not selected or p["id"] in selected
                           for day in days for item in monday_items(p, day, seed)]
    return ITEM_CACHE[key]


def monday(body):
    query = body.get("query", "")
    variables = body.get("variables") or {}
    scenario = people()
    roster, seed = scenario["people"], scenario["seed"]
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
        items = all_monday_items(roster, seed, selected)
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
    scenario = people()
    employee = next((p for p in scenario["people"] if p.get("vr_id") == str(report.get("employee_id"))), None)
    if employee is None:
        return {"data": []}
    start = datetime.fromisoformat(report["start_date"]).date()
    end = datetime.fromisoformat(report["end_date"]).date()
    today = datetime.now(TZ).date()
    prior_days = [value for value in weekdays() if value < today]
    recent_day = prior_days[-1] if prior_days else None
    rows = []
    for day in weekdays():
        if not start <= day <= end:
            continue
        values = fields(employee, day, scenario["seed"])
        minutes = values.get("vr_minutes")
        if day == recent_day and employee.get("missing_recent_punch"):
            minutes = minutes or 480
        if minutes is None:
            continue
        punches = punch_times(employee, day, scenario["seed"], minutes)
        if (day == recent_day and employee.get("missing_recent_punch") and
                employee["vr_id"] not in scenario.get("adjusted_recent_punches", [])):
            punches.pop(employee.get("missing_punch_index", 0))
        if path.endswith("/work_days"):
            # Today is deliberately absent: the API must use its time_cards fallback.
            if day == today:
                continue
            rows.append({"date": day.isoformat(), "total_time": f"{minutes//60:02}:{minutes%60:02}",
                         "time_cards": punches})
        else:
            rows.extend({"date": day.isoformat(), "time": value, "time_card_index": direction}
                        for value, direction in zip(punches, ("1ª Entrada", "1ª Saída", "2ª Entrada", "2ª Saída")))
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
                for p in people()["people"] if p.get("vr_id")]})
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
