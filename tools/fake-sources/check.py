"""Validate the deterministic sample without starting the HTTPS server."""
from collections import Counter
from datetime import datetime, timedelta
import io
import json

import server

scenario = server.people()
roster, seed = scenario["people"], scenario["seed"]
days = server.weekdays()
assert len(roster) == 45
assert next(p for p in roster if p["id"] == "1043")["name"] == "André Luiz Peixoto"
handler = object.__new__(server.Handler)
handler.wfile = io.BytesIO()
headers = {}
handler.send_response = lambda code: headers.update(status=code)
handler.send_header = lambda key, value: headers.update({key: value})
handler.end_headers = lambda: None
handler.respond(200, {"name": "André Luiz Peixoto"})
assert headers["Content-Type"] == "application/json; charset=utf-8"
assert json.loads(handler.wfile.getvalue().decode("utf-8"))["name"] == "André Luiz Peixoto"
assert Counter(p["kind"] for p in roster) == {"CLT": 38, "PJ": 7}
assert len(days) in (90, 91)
assert all(day.weekday() < 5 and day not in server.HOLIDAYS for day in days)
assert len({p["id"] for p in roster}) == len({p["email"] for p in roster}) == 45
assert {p["vr_id"] for p in roster if p.get("missing_recent_punch")} == {"2006", "2032"}
recent_day = max(day for day in days if day < datetime.now(server.TZ).date())
for vr_id in ("2006", "2032"):
    request = {"report": {"employee_id": vr_id, "start_date": recent_day.isoformat(),
                          "end_date": recent_day.isoformat()}}
    rows = server.vr(request, "/external_api/v1/reports/time_cards")["data"][0]["data"]
    expected = 4 if vr_id in scenario.get("adjusted_recent_punches", []) else 3
    assert len(rows) == expected

for person in roster:
    for day in days:
        values = server.fields(person, day, seed)
        items = server.monday_items(person, day, seed)
        if values["monday_minutes"] is None:
            assert not items
        else:
            assert 2 <= len(items) <= 6
            minutes = sum(int((datetime.fromisoformat(item["column_values"][1]["history"][0]["ended_at"])
                               - datetime.fromisoformat(item["column_values"][1]["history"][0]["started_at"]))
                              .total_seconds() // 60) for item in items)
            assert minutes == values["monday_minutes"]
        if values["vr_minutes"] is not None:
            punches = server.punch_times(person, day, seed, values["vr_minutes"])
            values_in_minutes = [int(value[:2]) * 60 + int(value[3:5]) for value in punches]
            assert values_in_minutes[1] - values_in_minutes[0] + values_in_minutes[3] - values_in_minutes[2] == values["vr_minutes"]

week = [day for day in days if day >= days[-1] - timedelta(days=6)]
above = []
for person in (p for p in roster if p["kind"] == "CLT"):
    pairs = [(v["monday_minutes"], v["vr_minutes"])
             for day in week if (v := server.fields(person, day, seed))["vr_minutes"] is not None
             and v["monday_minutes"] is not None]
    if pairs and abs(sum(m - v for m, v in pairs)) / sum(v for _, v in pairs) > .07:
        above.append(person["name"])

print(f"people={len(roster)} profiles={dict(Counter(p['profile'] for p in roster))}")
print(f"business_days={len(days)} from={days[0]} to={days[-1]}")
print(f"last_seven_calendar_days={week} above_7_percent={len(above)}: {', '.join(above)}")
assert 7 <= len(above) <= 11
