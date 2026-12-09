"""A stand-in for the sidecar's plugin API v2 (jellyfin-share 3.1.0), for testing the plugin without the sidecar.

Implements status, refresh, client.js and the library settings and preview routes of docs/plugin-api.md (in the
jellyfin-share repo) on fixed users and libraries. Owners, viewers, receivers, senders, borrowers and problems
follow the documented rules in a simplified form; folder checks are not modelled. The borrowing routes (catalog,
borrows, received) answer fixed bodies and record what they received, to check the plugin's forwarding. Run
through run-libraries.sh.

    python3 fake_sidecar.py <port> <token>

Test-only routes, without a token: GET /test/state returns the stored settings, the revision, the request
bodies received by PUT /plugin/v2/libraries, the number of previews and the borrowing requests received
("borrowing": method, path, user). POST /test/bump increases the revision, as if another administrator had
saved. POST /test/too-old makes every /plugin/v2/ route answer 404 not_found, as sidecars before 3.0.0;
POST /test/gone makes them answer 410 api_version_unsupported, as a sidecar that dropped v2; POST /test/normal
undoes both. POST /test/v30 acts as sidecar 3.0.0: no ownerEditing, viewers or /me routes, and ownerEditing in
a PUT is rejected; POST /test/v31 undoes it. GET /test/state also returns the /me requests received ("me":
method, path, user, body) and the stored preferences.
"""
import json
import re
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT, TOKEN = int(sys.argv[1]), sys.argv[2]
PREFIX = "/plugin/v2/"
ID = re.compile(r"^[0-9a-fA-F]{32}$|^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$")
A, B, C = "a" * 32, "b" * 32, "c" * 32

USERS = {
    A: {"name": "Alice", "allLibraries": False},
    B: {"name": "Bob", "allLibraries": False},
    C: {"name": "Admin", "allLibraries": True},
}
LIBRARIES = [  # listed by name
    {"id": "1" * 32, "name": "Family Movies", "kind": "movie", "locations": ["/media/family/movies"], "access": [A, B, C]},
    {"id": "2" * 32, "name": "Movies Alice", "kind": "movie", "locations": ["/media/alice/movies"], "access": [A, C]},
    {"id": "4" * 32, "name": "Movies Bob", "kind": "movie", "locations": ["/media/bob/movies"], "access": [B, C]},
    {"id": "3" * 32, "name": "Shows Bob", "kind": "series", "locations": ["/media/bob/shows"], "access": [B, C]},
]
INITIAL = {  # Family Movies and Shows Bob start not configured
    "2" * 32: {"owners": [A], "receive": True, "lend": False},
    "4" * 32: {"owners": [B], "receive": True, "lend": False},
}
CATALOG = {"libraries": [{"id": "2" * 32, "name": "Movies Alice", "kind": "movie", "owners": [{"id": A, "name": "Alice"}]}]}

lock = threading.Lock()
state = {"revision": 1, "settings": json.loads(json.dumps(INITIAL)), "puts": [], "previews": 0, "borrowing": [],
         "ownerEditing": True, "me": [], "preferences": {}}
MODE = "normal"  # "too-old": 404 on every v2 route; "gone": 410 api_version_unsupported
V31 = True  # POST /test/v30: behave as sidecar 3.0.0


def user(user_id):
    return {"id": user_id, "name": USERS[user_id]["name"]}


def by_name(ids):
    return sorted(ids, key=lambda u: USERS[u]["name"])


def effective_owners(library, setting):
    return [u for u in by_name(setting["owners"]) if u in USERS and u in library["access"]] if setting else []


def report(settings=None, owner_editing=None):
    """The libraries as GET lists them, with the stored settings or the given ones (for previews)."""
    settings = state["settings"] if settings is None else settings
    owner_editing = state["ownerEditing"] if owner_editing is None else owner_editing
    owned = {}  # (user, kind) -> settings of the libraries they own
    for library in LIBRARIES:
        setting = settings.get(library["id"])
        for owner in effective_owners(library, setting):
            owned.setdefault((owner, library["kind"]), []).append(setting)
    libraries = []
    for library in LIBRARIES:
        setting = settings.get(library["id"])
        access = by_name(library["access"])
        normal = [u for u in access if not USERS[u]["allLibraries"]]
        owners = effective_owners(library, setting)
        problems = []
        if setting is None:
            problems.append({"code": "unconfigured", "message": "This library is not configured"})
        else:
            for owner in setting["owners"]:
                if owner not in USERS:
                    problems.append({"code": "owner_unavailable", "message": "An owner is not an enabled Jellyfin user"})
                elif owner not in access:
                    problems.append({"code": "owner_without_access", "message": f"{USERS[owner]['name']} cannot open this library"})
        receives = []
        if setting and setting["receive"]:
            for owner in owners:
                if USERS[owner]["allLibraries"]:
                    continue
                senders = setting.get("receiveFrom")
                if senders is None:
                    receives.append({**user(owner), "from": None})
                elif any(u != owner and u in USERS for u in senders):
                    receives.append({**user(owner), "from": [user(u) for u in by_name(u for u in senders if u != owner and u in USERS)]})
        senders = [{**user(u), "eligible": (u, library["kind"]) in owned,
                    "reason": None if (u, library["kind"]) in owned else "owns_no_library"} for u in by_name(USERS)]
        borrowers = []
        for u in by_name(USERS):
            receiving = any(s["receive"] and s.get("receiveFrom") != [] for s in owned.get((u, library["kind"]), []))
            reason = ("opens_library" if u in access else "all_libraries" if USERS[u]["allLibraries"]
                      else None if receiving else "no_receiving_library")
            borrowers.append({**user(u), "eligible": reason is None, "reason": reason})
        lend_to = setting.get("lendTo") if setting else None
        lends = [user(b["id"]) for b in borrowers if setting and setting["lend"] and b["eligible"]
                 and (lend_to is None or b["id"] in lend_to)]
        libraries.append({
            "id": library["id"], "name": library["name"], "kind": library["kind"], "locations": library["locations"],
            "setting": setting,
            "suggestedOwners": normal if setting is None and len(normal) == 1 else [],
            "access": [{**user(u), "allLibraries": USERS[u]["allLibraries"]} for u in access],
            "owners": [user(u) for u in owners],
            "receivesFor": receives,
            "senders": senders,
            "borrowers": borrowers,
            "lendsTo": lends,
            "problems": problems,
        })
        if V31:
            libraries[-1]["viewers"] = [user(u) for u in normal if u not in owners]
    body = {"revision": state["revision"], "users": [user(u) for u in by_name(USERS)], "libraries": libraries}
    if V31:
        body["ownerEditing"] = owner_editing
    return body


def me(user_id, settings=None):
    """GET /plugin/v2/me for a user: the configured libraries they own."""
    full = report(settings)
    libraries = [{k: v for k, v in l.items() if k not in ("locations", "access", "suggestedOwners")}
                 for l in full["libraries"] if any(o["id"] == user_id for o in l["owners"])]
    return {"revision": state["revision"], "canEdit": state["ownerEditing"],
            "preferences": {"showControls": state["preferences"].get(user_id, {}).get("showControls", True)},
            "users": full["users"], "libraries": libraries}


def ids(value):
    return isinstance(value, list) and all(isinstance(u, str) and ID.match(u) for u in value)


def parse_settings(body, revision_required=True, owner=False):
    """Returns (revision, settings, ownerEditing or None) or raises ValueError, checking form only, as the API
    describes. owner: a /me/libraries body, without owners and ownerEditing."""
    data = json.loads(body)
    keys = {"revision", "libraries"} if revision_required else {"libraries"}
    allowed = {"revision", "libraries"} | ({"ownerEditing"} if V31 and not owner else set())
    if not isinstance(data, dict) or not keys <= set(data) or set(data) - allowed:
        raise ValueError("The body needs revision and libraries, and nothing else")
    if not isinstance(data.get("ownerEditing", True), bool):
        raise ValueError("ownerEditing must be a boolean")
    if ("revision" in data and type(data["revision"]) is not int) or not isinstance(data["libraries"], dict):
        raise ValueError("Malformed revision or libraries")
    settings = {}
    for key, value in data["libraries"].items():
        if not ID.match(key) or not isinstance(value, dict) or set(value) - {"owners", "receive", "receiveFrom", "lend", "lendTo"}:
            raise ValueError(f"Malformed setting for {key}")
        if owner and "owners" in value:
            raise ValueError(f"owners cannot be changed here ({key})")
        if owner:
            value = {**value, "owners": []}
        if not ids(value.get("owners")):
            raise ValueError(f"owners must be a list of user IDs ({key})")
        if not isinstance(value.get("receive", True), bool) or not isinstance(value.get("lend", False), bool):
            raise ValueError(f"receive and lend must be booleans ({key})")
        norm = lambda u: u.replace("-", "").lower()
        setting = {"owners": sorted({norm(u) for u in value["owners"]}), "receive": value.get("receive", True),
                   "lend": value.get("lend", False)}
        for field, flag in (("receiveFrom", "receive"), ("lendTo", "lend")):
            if field in value:
                if not setting[flag] or not ids(value[field]):
                    raise ValueError(f"{field} must be a list of user IDs, with {flag} true ({key})")
                setting[field] = sorted({norm(u) for u in value[field]})
        settings[norm(key)] = setting
    return data.get("revision"), settings, data.get("ownerEditing")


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

    def api(self, method):
        """Handles /plugin/... routes. Returns False for other paths."""
        if self.path.startswith("/plugin/v1/"):
            self.error(410, "api_version_unsupported", "This sidecar serves plugin API v2. Update the plugin")
            return True
        if not self.path.startswith(PREFIX):
            return False
        if MODE == "too-old":
            self.error(404, "not_found", "Not found")
            return True
        if MODE == "gone":
            self.error(410, "api_version_unsupported", "This sidecar no longer serves plugin API v2. Update the plugin")
            return True
        if not self.authorized():
            return True
        route = self.path[len(PREFIX):]
        if (method, route) == ("GET", "status"):
            self.send(200, {"apiVersion": 2, "ready": True})
        elif (method, route) == ("POST", "refresh"):
            self.send(202, {"accepted": True})
        elif (method, route) == ("GET", "libraries"):
            with lock:
                self.send(200, report())
        elif (method, route) == ("PUT", "libraries"):
            self.put_libraries()
        elif (method, route) == ("POST", "libraries/preview"):
            body = self.body()
            with lock:
                state["previews"] += 1
                try:
                    _, settings, owner_editing = parse_settings(body, revision_required=False)
                except (ValueError, json.JSONDecodeError) as e:
                    self.error(400, "invalid_request", str(e))
                    return True
                self.send(200, report(settings, owner_editing))
        elif V31 and route.split("/")[0] == "me":
            self.me(method, route)
        elif not self.borrowing(method, route):
            self.error(404, "not_found", "Not found")
        return True

    def put_libraries(self):
        body = self.body()
        with lock:
            state["puts"].append({"contentType": self.headers.get("Content-Type"),
                                  "userId": self.headers.get("X-Jellyfin-User-Id"), "body": body})
            try:
                revision, settings, owner_editing = parse_settings(body)
            except (ValueError, json.JSONDecodeError) as e:
                self.error(400, "invalid_request", str(e))
                return
            if revision != state["revision"]:
                self.error(409, "conflict", "The library settings changed in the meantime. Reload and retry")
                return
            state["settings"] = settings
            if owner_editing is not None:
                state["ownerEditing"] = owner_editing
            state["revision"] += 1
            self.send(200, report())

    def me(self, method, route):
        """The /me routes, for the user in X-Jellyfin-User-Id."""
        user_id = (self.headers.get("X-Jellyfin-User-Id") or "").replace("-", "").lower()
        body = self.body() if method in ("PUT", "POST") else None
        with lock:
            state["me"].append({"method": method, "path": self.path, "userId": user_id, "body": body})
            if not ID.match(user_id):
                self.error(400, "invalid_request", "Missing X-Jellyfin-User-Id")
            elif (method, route) == ("GET", "me"):
                self.send(200, me(user_id))
            elif (method, route) == ("GET", "me/preferences"):
                self.send(200, {"showControls": state["preferences"].get(user_id, {}).get("showControls", True)})
            elif (method, route) == ("PUT", "me/preferences"):
                try:
                    data = json.loads(body)
                    if not isinstance(data, dict) or set(data) - {"showControls"} or not isinstance(data.get("showControls", True), bool):
                        raise ValueError("Unknown or malformed preference")
                except (ValueError, json.JSONDecodeError) as e:
                    self.error(400, "invalid_request", str(e))
                    return
                state["preferences"].setdefault(user_id, {}).update(data)
                self.send(200, {"showControls": state["preferences"][user_id].get("showControls", True)})
            elif (method, route) in (("PUT", "me/libraries"), ("POST", "me/libraries/preview")):
                try:
                    revision, changes, _ = parse_settings(body, revision_required=method == "PUT", owner=True)
                except (ValueError, json.JSONDecodeError) as e:
                    self.error(400, "invalid_request", str(e))
                    return
                owned = {l["id"] for l in me(user_id)["libraries"]}
                if not state["ownerEditing"]:
                    self.error(403, "owner_editing_disabled", "An administrator turned owner editing off")
                elif set(changes) - owned:
                    self.error(403, "not_owner", "You do not own this library")
                elif method == "PUT" and revision != state["revision"]:
                    self.error(409, "conflict", "The settings changed in the meantime. Reload and retry")
                else:
                    settings = {k: dict(v) for k, v in state["settings"].items()}
                    for key, change in changes.items():
                        settings[key] = {**change, "owners": settings[key]["owners"]}
                    if method == "PUT":
                        state["settings"] = settings
                        state["revision"] += 1
                        self.send(200, me(user_id))
                    else:
                        self.send(200, me(user_id, settings))
            else:
                self.error(404, "not_found", "Not found")

    def borrowing(self, method, route):
        """Answers the borrowing routes with fixed bodies and records the request."""
        parts = route.split("?")[0].split("/")
        allowed = {"catalog": {"GET"}, "borrows": {"PUT", "DELETE"}, "received": {"GET", "DELETE"}}.get(parts[0], set())
        if method not in allowed or len(parts) > 2 or (parts[0] != "catalog" and len(parts) != 2):
            return False
        with lock:
            state["borrowing"].append({"method": method, "path": self.path, "userId": self.headers.get("X-Jellyfin-User-Id")})
        if parts[0] == "catalog" and len(parts) == 1:
            self.send(200, CATALOG)
        elif parts[0] == "catalog":
            if parts[1] != "2" * 32:
                self.error(403, "not_lendable", "This library is not lent to you")
            else:
                self.send(200, {"startIndex": 0, "total": 1, "items": [
                    {"id": "0123456789abcdef0123456789abcdef", "name": "Film", "year": 2004, "kind": "movie",
                     "received": False, "borrowed": False, "via": None, "canReturn": False}]})
        elif parts[0] == "borrows" and method == "PUT":
            self.error(409, "already_visible", "You already see Bob's copy of this item")
        elif parts[0] == "borrows":
            self.send(200, {"itemId": parts[1], "kind": "movie", "received": False, "borrowed": False, "via": None,
                            "canReturn": False, "library": None})
        elif method == "GET":
            self.error(404, "not_received", "This item is not a copy")
        else:
            self.error(403, "not_owner", "You may not remove this copy")
        return True

    def do_GET(self):
        if self.api("GET"):
            return
        if self.path == "/jellyfin-share/client.js":
            self.send(200, "/* fake client */", "text/javascript")
        elif self.path == "/test/state":
            with lock:
                self.send(200, state)
        else:
            self.error(404, "not_found", "Not found")

    def do_POST(self):
        global MODE
        if self.api("POST"):
            return
        if self.path in ("/test/v30", "/test/v31"):
            global V31
            V31 = self.path.endswith("v31")
            self.send(200, {"v31": V31})
        elif self.path in ("/test/too-old", "/test/gone", "/test/normal"):
            MODE = self.path.split("/")[-1]
            self.send(200, {"mode": MODE})
        elif self.path == "/test/bump":
            with lock:
                state["revision"] += 1
                self.send(200, {"revision": state["revision"]})
        else:
            self.error(404, "not_found", "Not found")

    def do_PUT(self):
        if not self.api("PUT"):
            self.error(404, "not_found", "Not found")

    def do_DELETE(self):
        if not self.api("DELETE"):
            self.error(404, "not_found", "Not found")

    def log_message(self, format, *args):
        sys.stderr.write("%s\n" % (format % args))


ThreadingHTTPServer(("0.0.0.0", PORT), Handler).serve_forever()
