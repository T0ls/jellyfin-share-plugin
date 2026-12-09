"""A stand-in for the sidecar's plugin API, for testing the plugin before the sidecar implements a route.

Implements status, refresh, client.js and the library settings and preview routes of docs/plugin-api.md (in the
jellyfin-share repo) on fixed users and libraries, with lending (sidecar 2.3.0). Owners, receivers and borrowers
follow the documented rules in a simplified form; folder checks are not modelled. The borrowing routes
(catalog, borrows, received) answer fixed bodies and record what they received, to check the plugin's
forwarding. Run through run-libraries.sh.

    python3 fake_sidecar.py <port> <token>

Test-only routes, without a token: GET /test/state returns the stored settings, the revision, the request
bodies received by PUT /plugin/v1/libraries and the number of previews; POST /test/bump increases the
revision, as if another administrator had saved; POST /test/preview-off turns the preview route off, as in
sidecars before 2.1.0; POST /test/lend-off drops "lend" from features and rejects lend, as sidecars before
2.3.0. GET /test/state also returns the borrowing requests received ("borrowing": method, path, user).
"""
import json
import re
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT, TOKEN = int(sys.argv[1]), sys.argv[2]
LEGACY_DEFAULT = {"mode": "auto", "receive": True}
LEND_DEFAULT = {"mode": "auto", "receive": True, "lend": False}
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
state = {"revision": 1, "settings": {}, "puts": [], "previews": 0, "borrowing": []}
PREVIEW = True  # POST /test/preview-off makes the preview route answer 404, as sidecars before 2.1.0
LEND = True  # POST /test/lend-off: no "lend" feature and no borrowing routes, as sidecars before 2.3.0
CATALOG = {"libraries": [{"id": "2" * 32, "name": "Movies Alice", "kind": "movie", "owners": [{"id": "a" * 32, "name": "Alice"}]}]}
ITEM = "0123456789abcdef0123456789abcdef"


def default():
    return LEND_DEFAULT if LEND else LEGACY_DEFAULT


def user(user_id):
    return {"id": user_id, "name": USERS[user_id]["name"]}


def report(settings=None):
    """The libraries as GET lists them, with the stored settings or the given ones (for previews)."""
    settings = state["settings"] if settings is None else settings
    libraries = []
    for library in LIBRARIES:
        setting = settings.get(library["id"], default())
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
        receives = []
        if setting.get("receive", True):
            for recipient in normal:
                senders = setting.get("receiveFrom")
                if senders is None:
                    receives.append({**user(recipient), "from": None})
                elif any(u != recipient and u in USERS for u in senders):
                    receives.append({**user(recipient), "from": [user(u) for u in sorted((u for u in senders if u != recipient and u in USERS),
                                                                       key=lambda u: USERS[u]["name"])]})
        entry = {
            "id": library["id"], "name": library["name"], "kind": library["kind"], "locations": library["locations"],
            "setting": setting,
            "access": [{**user(u), "allLibraries": USERS[u]["allLibraries"]} for u in access],
            "owners": [user(u) for u in owners],
            "receivesFor": receives,
            "problems": problems,
        }
        if LEND:
            # Borrowers: enabled users without access to this library or to all libraries, chosen by lendTo,
            # who can open a receiving library of the same kind.
            lend_to = setting.get("lendTo")
            entry["lendsTo"] = [user(u) for u in sorted(USERS, key=lambda u: USERS[u]["name"])
                                if setting.get("lend") and u not in access and not USERS[u]["allLibraries"]
                                and (lend_to is None or u in lend_to)
                                and any(other["kind"] == library["kind"] and u in other["access"]
                                        and settings.get(other["id"], default()).get("receive", True) for other in LIBRARIES)]
        libraries.append(entry)
    users = [user(u) for u in sorted(USERS, key=lambda u: USERS[u]["name"])]
    body = {"revision": state["revision"], "users": users, "libraries": libraries}
    if LEND:
        body["features"] = ["lend"]
    return body


def parse_settings(body, revision_required=True):
    """Returns (revision, settings) or raises ValueError, checking form only, as the API describes."""
    data = json.loads(body)
    keys = {"revision", "libraries"} if revision_required else {"libraries"}
    if not isinstance(data, dict) or not keys <= set(data) or set(data) - {"revision", "libraries"}:
        raise ValueError("The body needs revision and libraries")
    if ("revision" in data and type(data["revision"]) is not int) or not isinstance(data["libraries"], dict):
        raise ValueError("Malformed revision or libraries")
    settings = {}
    for key, value in data["libraries"].items():
        if not ID.match(key) or not isinstance(value, dict) or value.get("mode") not in MODES:
            raise ValueError(f"Malformed setting for {key}")
        fields = {"mode", "userId", "receive", "receiveFrom"} | ({"lend", "lendTo"} if LEND else set())
        if set(value) - fields or not isinstance(value.get("receive", True), bool) or not isinstance(value.get("lend", False), bool):
            raise ValueError(f"Unknown field in the setting for {key}")
        if (value["mode"] == "user") != ("userId" in value) or ("userId" in value and not ID.match(value["userId"])):
            raise ValueError(f"userId is required with mode user, and only then ({key})")
        setting = {"mode": value["mode"], "receive": value.get("receive", True)}
        if "receiveFrom" in value:
            senders = value["receiveFrom"]
            if not setting["receive"] or not isinstance(senders, list) or not all(isinstance(u, str) and ID.match(u) for u in senders):
                raise ValueError(f"receiveFrom must be a list of user IDs, with receive true ({key})")
            setting["receiveFrom"] = sorted({u.replace("-", "").lower() for u in senders})
        if LEND:
            setting["lend"] = value.get("lend", False)
        if "lendTo" in value:
            borrowers = value["lendTo"]
            if not setting["lend"] or not isinstance(borrowers, list) or not all(isinstance(u, str) and ID.match(u) for u in borrowers):
                raise ValueError(f"lendTo must be a list of user IDs, with lend true ({key})")
            setting["lendTo"] = sorted({u.replace("-", "").lower() for u in borrowers})
        if "userId" in value:
            setting["userId"] = value["userId"].replace("-", "").lower()
        settings[key.replace("-", "").lower()] = setting
    return data.get("revision"), settings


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

    def borrowing(self, method):
        """Answers the borrowing routes with fixed bodies and records the request. Returns False if the path is
        not one of them."""
        path = self.path.split("?")[0]
        parts = path.split("/")[3:]  # after /plugin/v1/
        if not LEND or not parts or parts[0] not in ("catalog", "borrows", "received"):
            return False
        allowed = {"catalog": {"GET"}, "borrows": {"PUT", "DELETE"}, "received": {"GET", "DELETE"}}[parts[0]]
        if method not in allowed or len(parts) > 2 or (parts[0] != "catalog" and len(parts) != 2):
            return False
        if not self.authorized():
            return True
        with lock:
            state["borrowing"].append({"method": method, "path": self.path, "userId": self.headers.get("X-Jellyfin-User-Id")})
        if parts[0] == "catalog" and len(parts) == 1:
            self.send(200, CATALOG)
        elif parts[0] == "catalog":
            if parts[1] != "2" * 32:
                self.error(403, "not_lendable", "This library is not lent to you")
            else:
                self.send(200, {"startIndex": 0, "total": 1, "items": [
                    {"id": ITEM, "name": "Film", "year": 2004, "kind": "movie", "received": False, "borrowed": False}]})
        elif parts[0] == "borrows":
            received = method == "PUT"
            self.send(200, {"itemId": parts[1], "kind": "movie", "received": received, "borrowed": received,
                            "library": {"id": "1" * 32, "name": "Family Movies"} if received else None})
        elif method == "GET":
            self.error(404, "not_received", "This item is not a share or borrow you received")
        else:
            self.send(200, {"itemId": parts[1], "kind": "movie", "borrowed": True, "from": None,
                            "library": {"id": "2" * 32, "name": "Movies Alice"}})
        return True

    def do_DELETE(self):
        if not self.borrowing("DELETE"):
            self.error(404, "not_found", "Not found")

    def do_GET(self):
        if self.borrowing("GET"):
            return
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
        if self.path == "/test/lend-off":
            global LEND
            LEND = False
            self.send(200, {"lend": False})
        elif self.path == "/test/preview-off":
            global PREVIEW
            PREVIEW = False
            self.send(200, {"preview": False})
        elif self.path == "/test/bump":
            with lock:
                state["revision"] += 1
                self.send(200, {"revision": state["revision"]})
        elif self.path == "/plugin/v1/refresh":
            if self.authorized():
                self.send(202, {"accepted": True})
        elif self.path == "/plugin/v1/libraries/preview" and PREVIEW:
            if self.authorized():
                body = self.body()
                with lock:
                    state["previews"] += 1
                    try:
                        _, settings = parse_settings(body, revision_required=False)
                    except (ValueError, json.JSONDecodeError) as e:
                        self.error(400, "invalid_request", str(e))
                        return
                    self.send(200, report({k: v for k, v in settings.items() if v != default()}))
        else:
            self.error(404, "not_found", "Not found")

    def do_PUT(self):
        if self.borrowing("PUT"):
            return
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
            state["settings"] = {k: v for k, v in settings.items() if v != default()}
            state["revision"] += 1
            self.send(200, report())

    def log_message(self, format, *args):
        sys.stderr.write("%s\n" % (format % args))


ThreadingHTTPServer(("0.0.0.0", PORT), Handler).serve_forever()
