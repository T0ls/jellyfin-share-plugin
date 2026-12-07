"""A stand-in for the sidecar's plugin API, for testing the plugin before the sidecar implements a route.

Implements status, refresh, client.js and the library settings routes of docs/plugin-api.md (in the
jellyfin-share repo) on fixed users and libraries. Owners and receivers follow the documented rules in a
simplified form; folder checks are not modelled. Run through run-libraries.sh.

    python3 fake_sidecar.py <port> <token>

Test-only routes, without a token: GET /test/state returns the stored settings, the revision and the request
bodies received by PUT /plugin/v1/libraries; POST /test/bump increases the revision, as if another
administrator had saved.
"""
import json
import re
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT, TOKEN = int(sys.argv[1]), sys.argv[2]
DEFAULT = {"mode": "auto", "receive": True}
MODES = {"auto", "user", "everyone", "none"}
ID = re.compile(r"^[0-9a-fA-F]{32}$|^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$")

USERS = {
    "a" * 32: {"name": "Alice", "allLibraries": False},
    "b" * 32: {"name": "Bob", "allLibraries": False},
    "c" * 32: {"name": "Admin", "allLibraries": True},
}
LIBRARIES = [  # listed by name
    {"id": "1" * 32, "name": "Family Movies", "kind": "movie", "locations": ["/media/family/movies"],
     "access": ["a" * 32, "b" * 32, "c" * 32]},
    {"id": "2" * 32, "name": "Movies Alice", "kind": "movie", "locations": ["/media/alice/movies"],
     "access": ["a" * 32, "c" * 32]},
    {"id": "3" * 32, "name": "Shows Bob", "kind": "series", "locations": ["/media/bob/shows"],
     "access": ["b" * 32, "c" * 32]},
]

lock = threading.Lock()
state = {"revision": 1, "settings": {}, "puts": []}


def user(user_id):
    return {"id": user_id, "name": USERS[user_id]["name"]}


def report():
    libraries = []
    for library in LIBRARIES:
        setting = state["settings"].get(library["id"], DEFAULT)
        access = sorted(library["access"], key=lambda u: USERS[u]["name"])
        normal = [u for u in access if not USERS[u]["allLibraries"]]
        problems, owners = [], []
        if setting["mode"] == "auto":
            if len(normal) == 1:
                owners = normal
            else:
                problems.append({"code": "no_single_user",
                                 "message": f"{len(normal)} users can open this library, so it has no automatic owner"})
        elif setting["mode"] == "user":
            if setting["userId"] not in USERS:
                problems.append({"code": "owner_unavailable", "message": "The owner is not an enabled Jellyfin user"})
            elif setting["userId"] not in access:
                problems.append({"code": "owner_without_access", "message": "The owner cannot open this library"})
            else:
                owners = [setting["userId"]]
        elif setting["mode"] == "everyone":
            owners = access
        receives = normal if setting.get("receive", True) else []
        libraries.append({
            "id": library["id"], "name": library["name"], "kind": library["kind"], "locations": library["locations"],
            "setting": setting,
            "access": [{**user(u), "allLibraries": USERS[u]["allLibraries"]} for u in access],
            "owners": [user(u) for u in owners],
            "receivesFor": [user(u) for u in receives],
            "problems": problems,
        })
    return {"revision": state["revision"], "libraries": libraries}


def parse_settings(body):
    """Returns (revision, settings) or raises ValueError, checking form only, as the API describes."""
    data = json.loads(body)
    if not isinstance(data, dict) or set(data) != {"revision", "libraries"}:
        raise ValueError("The body needs revision and libraries")
    if type(data["revision"]) is not int or not isinstance(data["libraries"], dict):
        raise ValueError("Malformed revision or libraries")
    settings = {}
    for key, value in data["libraries"].items():
        if not ID.match(key) or not isinstance(value, dict) or value.get("mode") not in MODES:
            raise ValueError(f"Malformed setting for {key}")
        if set(value) - {"mode", "userId", "receive"} or not isinstance(value.get("receive", True), bool):
            raise ValueError(f"Unknown field in the setting for {key}")
        if (value["mode"] == "user") != ("userId" in value) or ("userId" in value and not ID.match(value["userId"])):
            raise ValueError(f"userId is required with mode user, and only then ({key})")
        setting = {"mode": value["mode"], "receive": value.get("receive", True)}
        if "userId" in value:
            setting["userId"] = value["userId"].replace("-", "").lower()
        settings[key.replace("-", "").lower()] = setting
    return data["revision"], settings


class Handler(BaseHTTPRequestHandler):
    def send(self, status, body, content_type="application/json"):
        raw = (json.dumps(body) if content_type == "application/json" else body).encode()
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def error(self, status, code, message):
        self.send(status, {"code": code, "message": message})

    def authorized(self):
        if self.headers.get("Authorization") != f"Bearer {TOKEN}":
            self.error(401, "unauthorized", "Missing or wrong plugin token")
            return False
        return True

    def body(self):
        return self.rfile.read(int(self.headers.get("Content-Length") or 0)).decode()

    def do_GET(self):
        if self.path == "/jellyfin-share/client.js":
            self.send(200, "/* fake client */", "text/javascript")
        elif self.path == "/test/state":
            with lock:
                self.send(200, state)
        elif self.path == "/plugin/v1/status":
            if self.authorized():
                self.send(200, {"apiVersion": 1, "ready": True})
        elif self.path == "/plugin/v1/libraries":
            if self.authorized():
                with lock:
                    self.send(200, report())
        else:
            self.error(404, "not_found", "Not found")

    def do_POST(self):
        if self.path == "/test/bump":
            with lock:
                state["revision"] += 1
                self.send(200, {"revision": state["revision"]})
        elif self.path == "/plugin/v1/refresh":
            if self.authorized():
                self.send(202, {"accepted": True})
        else:
            self.error(404, "not_found", "Not found")

    def do_PUT(self):
        if self.path != "/plugin/v1/libraries":
            self.error(404, "not_found", "Not found")
            return
        if not self.authorized():
            return
        body = self.body()
        with lock:
            state["puts"].append({"contentType": self.headers.get("Content-Type"),
                                  "userId": self.headers.get("X-Jellyfin-User-Id"), "body": body})
            try:
                revision, settings = parse_settings(body)
            except (ValueError, json.JSONDecodeError) as e:
                self.error(400, "invalid_request", str(e))
                return
            if revision != state["revision"]:
                self.error(409, "conflict", "The library settings changed in the meantime. Reload and retry")
                return
            state["settings"] = {k: v for k, v in settings.items() if v != DEFAULT}
            state["revision"] += 1
            self.send(200, report())

    def log_message(self, format, *args):
        sys.stderr.write("%s\n" % (format % args))


ThreadingHTTPServer(("0.0.0.0", PORT), Handler).serve_forever()
