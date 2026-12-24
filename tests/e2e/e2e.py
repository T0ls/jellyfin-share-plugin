"""End-to-end checks against a throwaway Jellyfin with the plugin and a sidecar. Run through run.sh.

setup: completes the startup wizard, creates alice and bob with one personal movie library each, an API key
for the sidecar, and the plugin configuration. Prints the API key.
test: checks the plugin's endpoints, library ownership settings, borrowing, the Web client injection, and refresh
notifications on user and library changes. Leaves alice's library lending to everyone, for the browser test. Exits with status 1 if any check fails.
"""
import argparse
import json
import os
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

PLUGIN_ID = "6462b145-a660-4ca1-befb-dc8eaf087c9c"
CLIENT = 'MediaBrowser Client="jfs-e2e", Device="e2e", DeviceId="jfs-e2e", Version="1"'
SCRIPT_TAG = '<script defer src="../JellyfinShare/client.js"></script>'
failures = 0


def request(base, method, path, body=None, token=None, headers=None, raw=None):
    """Returns (status, headers, body bytes). Never raises on HTTP errors. raw: body bytes, sent as is."""
    auth = CLIENT + (f', Token="{token}"' if token else "")
    req = urllib.request.Request(base + path, method=method,
                                 data=raw if raw is not None else json.dumps(body).encode() if body is not None else None,
                                 headers={"Authorization": auth, "Content-Type": "application/json", **(headers or {})})
    try:
        with urllib.request.urlopen(req, timeout=180) as r:
            return r.status, r.headers, r.read()
    except urllib.error.HTTPError as e:
        return e.code, e.headers, e.read()


def call(base, method, path, body=None, token=None):
    status, _, raw = request(base, method, path, body, token)
    if status >= 300:
        sys.exit(f"{method} {path} -> {status} {raw[:300]!r}")
    return json.loads(raw) if raw else None


def check(name, ok, detail=""):
    global failures
    failures += 0 if ok else 1
    print(f"{'PASS' if ok else 'FAIL'}  {name}" + (f"  ({detail})" if detail else ""), flush=True)


def login(base, name, password):
    return call(base, "POST", "/Users/AuthenticateByName", {"Username": name, "Pw": password})["AccessToken"]


def set_access(base, admin, user_id, folder_ids):
    policy = call(base, "GET", f"/Users/{user_id}", token=admin)["Policy"]
    policy.update(EnableAllFolders=False, EnabledFolders=folder_ids, EnableContentDeletion=False)
    call(base, "POST", f"/Users/{user_id}/Policy", policy, admin)


def start_wizard(base):
    """Sends the first startup wizard step, waiting while Jellyfin finishes loading (it answers 503 or resets
    connections until then)."""
    startup = {"UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"}
    for _ in range(60):
        try:
            if request(base, "POST", "/Startup/Configuration", startup)[0] != 503:
                break
        except OSError:
            pass
        time.sleep(1)
    call(base, "POST", "/Startup/Configuration", startup)


def setup(args):
    base = args.url
    start_wizard(base)
    call(base, "GET", "/Startup/User")
    call(base, "POST", "/Startup/User", {"Name": "admin", "Password": "adminpw"})
    call(base, "POST", "/Startup/Complete")
    admin = login(base, "admin", "adminpw")

    users = {name: call(base, "POST", "/Users/New", {"Name": name, "Password": name + "pw"}, admin)["Id"]
             for name in ("alice", "bob")}
    for name in users:
        query = urllib.parse.urlencode({"name": f"{name} movies", "collectionType": "movies", "refreshLibrary": "false"})
        call(base, "POST", f"/Library/VirtualFolders?{query}",
             {"LibraryOptions": {"PathInfos": [{"Path": f"/media/{name}/movies"}]}}, admin)
    folders = {f["Name"]: f["ItemId"] for f in call(base, "GET", "/Library/VirtualFolders", token=admin)}
    for name, user_id in users.items():
        set_access(base, admin, user_id, [folders[f"{name} movies"]])

    call(base, "POST", "/Auth/Keys?app=jfs-e2e-sidecar", token=admin)
    api_key = next(k["AccessToken"] for k in call(base, "GET", "/Auth/Keys", token=admin)["Items"]
                   if k["AppName"] == "jfs-e2e-sidecar")
    call(base, "POST", f"/Plugins/{PLUGIN_ID}/Configuration",
         {"SidecarUrl": args.sidecar_url, "PluginToken": args.token, "InjectWebClient": True}, admin)

    call(base, "POST", "/Library/Refresh", token=admin)
    alice = login(base, "alice", "alicepw")
    movie = None
    for _ in range(90):
        items = call(base, "GET", f"/Items?userId={users['alice']}&recursive=true&includeItemTypes=Movie", token=alice)["Items"]
        if items:
            movie = items[0]["Id"]
            break
        time.sleep(1)
    if movie is None:
        sys.exit("The movie did not appear in alice's library")

    json.dump({"admin": admin, "alice": alice, "bob": login(base, "bob", "bobpw"), "apiKey": api_key,
               "users": users, "movie": movie}, open(args.state, "w"))
    print(api_key)


def test(args):
    base = args.url
    s = json.load(open(args.state))
    admin, alice, bob, movie = s["admin"], s["alice"], s["bob"], s["movie"]
    alice_id, bob_id = s["users"]["alice"], s["users"]["bob"]
    bob_dashed = str(__import__("uuid").UUID(bob_id)).upper()
    link = os.path.join(args.media, "bob", "movies", "Film (2020)")

    print("== Connection", flush=True)
    status = {}
    for _ in range(90):
        status = call(base, "GET", "/JellyfinShare/Status", token=admin)
        if status.get("Ready"):
            break
        time.sleep(1)
    check("sidecar reachable and ready", status.get("Ready") is True and status.get("ApiVersion") == 2, json.dumps(status))

    def api(name, want, method, path, token):
        code, headers, raw = request(base, method, path, token=token)
        body = json.loads(raw) if raw and headers.get_content_type() == "application/json" else None
        check(name, code == want, f"{code} {raw[:120].decode(errors='replace')}")
        return headers, body

    print("== Libraries", flush=True)
    code, headers, raw = request(base, "GET", "/JellyfinShare/Libraries", token=admin)
    libraries = json.loads(raw) if code == 200 else {"revision": 0, "libraries": []}
    by_name = {l["name"]: l for l in libraries.get("libraries", [])}
    check("administrator reads the libraries", code == 200 and sorted(by_name) == ["alice movies", "bob movies"]
          and headers.get("Cache-Control") == "no-store", f"{code} {sorted(by_name)}")
    check("new libraries are not configured, and suggest their only user as owner",
          all(by_name.get(f"{n} movies", {}).get("setting", 0) is None
              and by_name.get(f"{n} movies", {}).get("suggestedOwners") == [s["users"][n]] for n in ("alice", "bob")),
          json.dumps({n: (l["setting"], l["suggestedOwners"]) for n, l in by_name.items()}))
    _, body = api("owner reads the share state of an unconfigured library", 403, "GET", f"/JellyfinShare/Items/{movie}", alice)
    check("nobody shares from an unconfigured library", body and body.get("code") == "not_participant", json.dumps(body))
    alice_library = by_name.get("alice movies", {}).get("id")
    bob_library = by_name.get("bob movies", {}).get("id")
    # Every PUT sends all configured libraries: one left out becomes not configured.
    configured = {alice_library: {"owners": [alice_id]}, bob_library: {"owners": [bob_id]}}

    def put_libraries(changes=None, revision=None):
        settings = {k: v for k, v in {**configured, **(changes or {})}.items() if v is not None}
        code, _, raw = request(base, "PUT", "/JellyfinShare/Libraries", token=admin, raw=json.dumps(
            {"revision": libraries["revision"] if revision is None else revision, "libraries": settings}).encode())
        body = json.loads(raw) if raw else {}
        if code == 200:
            libraries["revision"] = body["revision"]
        return code, body

    code, body = put_libraries()
    owners = {l["name"]: [o["name"] for o in l["owners"]] for l in body.get("libraries", [])}
    check("administrator makes each user the owner of their library", code == 200
          and owners == {"alice movies": ["alice"], "bob movies": ["bob"]}
          and all(not l["problems"] for l in body.get("libraries", [])), f"{code} {owners}")

    print("== Sharing API", flush=True)
    headers, body = api("owner reads the share state", 200, "GET", f"/JellyfinShare/Items/{movie}", alice)
    check("share state is not cached", headers.get("Cache-Control") == "no-store")
    check("bob is a recipient, not shared", body and [{k: r.get(k) for k in ("id", "name", "shared")} for r in body["recipients"]]
          == [{"id": bob_id, "name": "bob", "shared": False}], json.dumps(body))
    _, body = api("owner shares with bob (dashed recipient ID)", 200, "PUT", f"/JellyfinShare/Items/{movie}/Shares/{bob_dashed}", alice)
    check("share creates the link", os.path.isdir(link))
    check("response shows the share", body and body["recipients"][0]["shared"] is True)
    api("sharing again is idempotent", 200, "PUT", f"/JellyfinShare/Items/{movie}/Shares/{bob_id}", alice)
    api("another user cannot see the item", 404, "GET", f"/JellyfinShare/Items/{movie}", bob)
    api("owner cannot share with themselves", 400, "PUT", f"/JellyfinShare/Items/{movie}/Shares/{alice_id}", alice)
    api("owner unshares", 200, "DELETE", f"/JellyfinShare/Items/{movie}/Shares/{bob_id}", alice)
    check("unshare removes the link", not os.path.exists(link))
    api("unsharing again is idempotent", 200, "DELETE", f"/JellyfinShare/Items/{movie}/Shares/{bob_id}", alice)
    api("unknown item", 404, "GET", "/JellyfinShare/Items/00000000000000000000000000000001", alice)
    api("no session", 401, "GET", f"/JellyfinShare/Items/{movie}", None)
    api("API key without user", 403, "GET", f"/JellyfinShare/Items/{movie}", s["apiKey"])
    api("status is for administrators", 403, "GET", "/JellyfinShare/Status", alice)

    print("== Library settings", flush=True)
    api("other users cannot read library settings", 403, "GET", "/JellyfinShare/Libraries", alice)
    code, _, raw = request(base, "POST", "/JellyfinShare/Libraries/Preview", token=admin, raw=json.dumps(
        {"libraries": {**configured, bob_library: {"owners": [], "receive": False}}}).encode())
    preview = {l["name"]: l for l in json.loads(raw).get("libraries", [])} if code == 200 else {}
    check("a preview shows the effect of unsaved settings", code == 200
          and preview.get("bob movies", {}).get("owners") == [] and preview["bob movies"]["receivesFor"] == [],
          f"{code} {raw[:200]!r}")
    _, _, raw = request(base, "GET", "/JellyfinShare/Libraries", token=admin)
    after = json.loads(raw)
    check("a preview saves nothing", after["revision"] == libraries["revision"] and all(
        l["setting"] == {"owners": [s["users"][l["name"].split()[0]]], "receive": True, "lend": False}
        for l in after["libraries"]), json.dumps([l["setting"] for l in after["libraries"]]))
    api("other users cannot preview library settings", 403, "POST", "/JellyfinShare/Libraries/Preview", alice)
    code, body = put_libraries({bob_library: {"owners": [bob_id], "receive": False}})
    check("administrator saves library settings", code == 200, f"{code} {body}")
    _, body = api("owner reads the share state", 200, "GET", f"/JellyfinShare/Items/{movie}", alice)
    check("a library that does not receive takes its owner off the recipients", body and body["recipients"] == [], json.dumps(body))
    code, body = put_libraries({bob_library: {"owners": [bob_id], "receiveFrom": [bob_id]}})
    _, item = api("owner reads the share state", 200, "GET", f"/JellyfinShare/Items/{movie}", alice)
    check("a library that receives only from other users is not offered to alice", code == 200 and item
          and item["recipients"] == [], f"{code} {json.dumps(item)}")
    code, body = put_libraries({bob_library: {"owners": [bob_id], "receiveFrom": [alice_id]}})
    bob_entry = next((l for l in body.get("libraries", []) if l["id"] == bob_library), {})
    _, item = api("owner reads the share state", 200, "GET", f"/JellyfinShare/Items/{movie}", alice)
    check("a library that receives from alice is offered, and says so", code == 200 and item
          and [r["name"] for r in item["recipients"]] == ["bob"]
          and bob_entry.get("receivesFor") == [{"id": bob_id, "name": "bob", "from": [{"id": alice_id, "name": "alice"}]}],
          json.dumps(bob_entry.get("receivesFor")))
    code, body = put_libraries({bob_library: None})
    bob_entry = next((l for l in body.get("libraries", []) if l["id"] == bob_library), {})
    _, item = api("owner reads the share state", 200, "GET", f"/JellyfinShare/Items/{movie}", alice)
    check("a library left out of the settings becomes not configured, and its user receives nothing",
          code == 200 and bob_entry.get("setting", 0) is None and item and item["recipients"] == [],
          f"{code} {bob_entry.get('setting')} {json.dumps(item)}")
    code, _ = put_libraries()
    check("library settings go back to one owner each", code == 200, f"{code}")
    code, _, raw = request(base, "PUT", "/JellyfinShare/Libraries", token=admin, raw=json.dumps(
        {"revision": libraries["revision"] - 1, "libraries": configured}).encode())
    check("a stale revision is refused", code == 409 and json.loads(raw).get("code") == "conflict", f"{code}")
    if alice_library:
        configured[alice_library] = borrowing(base, s, alice_library, put_libraries, link, api)

    print("== Web client", flush=True)
    for path in ("/web/", "/web/index.html"):
        for encoding in ("identity", "gzip, br"):
            code, headers, raw = request(base, "GET", path, headers={"Accept-Encoding": encoding})
            page = raw.decode(errors="replace")
            check(f"{path} ({encoding}) loads the client once",
                  code == 200 and page.count(SCRIPT_TAG) == 1 and f"{SCRIPT_TAG}</body>" in page
                  and "Content-Encoding" not in headers and "ETag" not in headers)
    code, _, _ = request(base, "GET", "/web/index.html", headers={"If-None-Match": "*"})
    check("conditional request gets the full page", code == 200)
    code, headers, raw = request(base, "GET", "/JellyfinShare/client.js")
    check("client.js is served through Jellyfin", code == 200 and headers.get_content_type() == "text/javascript"
          and raw.startswith(b"/* Add share controls"))
    code, _, _ = request(base, "GET", "/jellyfin-share/client.js")
    check("no reverse proxy is involved", code == 404)

    print("== Refresh notifications", flush=True)

    def refresh_calls():
        logs = subprocess.run(["docker", "logs", args.sidecar_container], capture_output=True, text=True)
        return (logs.stdout + logs.stderr).count("POST /plugin/v2/refresh")

    def recipients():
        return sorted(r["name"] for r in call(base, "GET", f"/JellyfinShare/Items/{movie}", token=alice)["recipients"])

    def step(name, action, want):
        before = refresh_calls()
        start = time.monotonic()
        action()
        seen = None
        for _ in range(40):  # 20 s, far below the sidecar's 5-minute re-read
            time.sleep(0.5)
            seen = recipients()
            if seen == want:
                break
        took = time.monotonic() - start
        time.sleep(6)  # room for unwanted extra calls
        calls = refresh_calls() - before
        check(name, seen == want and calls == 1, f"{calls} refresh call(s), recipients {seen} after {took:.1f}s")

    carol = {}
    step("user created", lambda: carol.update(id=call(base, "POST", "/Users/New", {"Name": "carol", "Password": "x"}, admin)["Id"]), ["bob"])
    os.makedirs(os.path.join(args.media, "carol", "movies"), exist_ok=True)
    query = urllib.parse.urlencode({"name": "carol movies", "collectionType": "movies", "refreshLibrary": "true"})
    step("library added", lambda: call(base, "POST", f"/Library/VirtualFolders?{query}",
                                       {"LibraryOptions": {"PathInfos": [{"Path": "/media/carol/movies"}]}}, admin), ["bob"])

    # carol owns her new library before she can open it: the setting applies once the sidecar re-reads her access.
    folders = {f["Name"]: f["ItemId"] for f in call(base, "GET", "/Library/VirtualFolders", token=admin)}
    carol_library = folders["carol movies"].replace("-", "").lower()
    configured[carol_library] = {"owners": [carol["id"].replace("-", "").lower()]}
    code, _ = put_libraries()
    check("carol is made owner of her library", code == 200, f"{code}")

    def give_access():
        set_access(base, admin, carol["id"], [folders["carol movies"]])

    step("library access changed", give_access, ["bob", "carol"])

    def burst():
        for _ in range(5):
            policy = call(base, "GET", f"/Users/{carol['id']}", token=admin)["Policy"]
            policy["EnableContentDeletion"] = not policy.get("EnableContentDeletion", False)
            call(base, "POST", f"/Users/{carol['id']}/Policy", policy, admin)

    step("burst of 5 user updates", burst, ["bob", "carol"])

    # A share with carol, then her library and carol herself are removed (sidecar 3.3.0, plugin 0.10.0.0).
    carol_folder = os.path.join(args.media, "carol", "movies")
    carol_id = carol["id"].replace("-", "").lower()
    state = call(base, "PUT", f"/JellyfinShare/Items/{movie}/Shares/{carol_id}", token=alice)
    carol_copy = [name for name in os.listdir(carol_folder) if name != ".jellyfin-share"]
    check("alice shares with carol", any(r["id"] == carol_id and r["shared"] for r in state["recipients"])
          and len(carol_copy) == 1, f"{carol_copy}")

    def sidecar_log():
        logs = subprocess.run(["docker", "logs", args.sidecar_container], capture_output=True, text=True)
        return logs.stdout + logs.stderr

    # carol still has her copy, so she stays among the recipients, to be unshared.
    step("library removed", lambda: call(base, "DELETE", "/Library/VirtualFolders?" + urllib.parse.urlencode(
        {"name": "carol movies", "refreshLibrary": "true"}), token=admin), ["bob", "carol"])
    check("removing the library deletes no file and is logged",
          os.path.lexists(os.path.join(carol_folder, carol_copy[0]))
          and f"was removed from Jellyfin. Nothing was deleted: 1 shares" in sidecar_log())
    step("user deleted", lambda: call(base, "DELETE", f"/Users/{carol['id']}", token=admin), ["bob"])
    check("the deleted user's copy nobody else sees is removed",
          not os.path.lexists(os.path.join(carol_folder, carol_copy[0]))
          and f"of {carol_id}, who was deleted: nobody else sees it" in sidecar_log()
          and "Ignored the deletion" not in sidecar_log())
    configured.pop(carol_library, None)

    suspension(base, args, s, configured, put_libraries, api)

    sys.exit(1 if failures else 0)


def bob_copy(base, s, present=True):
    """Waits until bob's library lists a movie (present) or none, and returns its ID or None."""
    bob_id = s["users"]["bob"]
    for _ in range(90):
        items = call(base, "GET", f"/Items?userId={bob_id}&recursive=true&includeItemTypes=Movie", token=s["bob"])["Items"]
        if bool(items) == present:
            return items[0]["Id"] if items else None
        time.sleep(1)
    return items[0]["Id"] if items else None


def suspension(base, args, s, configured, put_libraries, api):
    """Copies a user would see twice: carol owns her own movies and views bob's. Leaves carol and her library in place,
    with no copies, so the browser test shows her among the viewers of bob's copies."""
    print("== Paused and restored copies", flush=True)
    admin, alice, bob, movie = s["admin"], s["alice"], s["bob"], s["movie"]
    carol_id = call(base, "POST", "/Users/New", {"Name": "carol", "Password": "carolpw"}, admin)["Id"]
    carol = login(base, "carol", "carolpw")
    query = urllib.parse.urlencode({"name": "carol movies", "collectionType": "movies", "refreshLibrary": "true"})
    call(base, "POST", f"/Library/VirtualFolders?{query}", {"LibraryOptions": {"PathInfos": [{"Path": "/media/carol/movies"}]}}, admin)
    folders = {f["Name"]: f["ItemId"] for f in call(base, "GET", "/Library/VirtualFolders", token=admin)}
    set_access(base, admin, carol_id, [folders["carol movies"], folders["bob movies"]])
    carol_id, carol_library = carol_id.replace("-", "").lower(), folders["carol movies"].replace("-", "").lower()
    bob_library = folders["bob movies"].replace("-", "").lower()
    for _ in range(40):  # the plugin's refresh notification makes the sidecar re-read users and access
        libraries = call(base, "GET", "/JellyfinShare/Libraries", token=admin)["libraries"]
        bob_entry = next((l for l in libraries if l["id"] == bob_library), {})
        if any(u["id"] == carol_id for u in bob_entry.get("access", [])) and any(l["id"] == carol_library for l in libraries):
            break
        time.sleep(0.5)
    configured[carol_library] = {"owners": [carol_id]}
    code, body = put_libraries()
    bob_entry = next((l for l in body.get("libraries", []) if l["id"] == bob_library), {})
    check("carol owns her library and views bob's", code == 200 and [o["name"] for o in bob_entry.get("owners", [])] == ["bob"]
          and "carol" in [u["name"] for u in bob_entry.get("access", [])], f"{code}")

    carol_link = os.path.join(args.media, "carol", "movies", "Film (2020)")
    bob_link = os.path.join(args.media, "bob", "movies", "Film (2020)")
    api("carol borrows the movie", 200, "PUT", f"/JellyfinShare/Borrows/{movie}", carol)
    check("carol's copy is linked", os.path.lexists(carol_link))
    api("bob borrows the same movie", 200, "PUT", f"/JellyfinShare/Borrows/{movie}", bob)
    check("bob's copy pauses carol's, since she sees his", os.path.lexists(bob_link) and not os.path.lexists(carol_link))
    _, body = api("alice reads the share state", 200, "GET", f"/JellyfinShare/Items/{movie}", alice)
    rows = {r["name"]: r for r in (body or {}).get("recipients", [])}
    check("alice sees carol's copy as paused and carol among the viewers of bob's",
          rows.get("carol", {}).get("suspended") is True and rows.get("carol", {}).get("shared") is True
          and rows.get("bob", {}).get("suspended") is False
          and [v["name"] for v in rows.get("bob", {}).get("viewers", [])] == ["bob", "carol"], json.dumps(body))
    _, body = api("carol cannot borrow again what she sees in bob's library", 409, "PUT", f"/JellyfinShare/Borrows/{movie}", carol)
    check("already_visible carries its code", (body or {}).get("code") == "already_visible", json.dumps(body))
    _, body = api("carol cannot return bob's copy from the catalog", 403, "DELETE", f"/JellyfinShare/Borrows/{movie}", carol)
    check("not_owner carries its code", (body or {}).get("code") == "not_owner", json.dumps(body))
    check("bob's copy stays", os.path.lexists(bob_link))
    copy = None
    for _ in range(90):
        items = call(base, "GET", f"/Items?userId={carol_id}&recursive=true&includeItemTypes=Movie&fields=Path", token=carol)["Items"]
        copy = next((i["Id"] for i in items if (i.get("Path") or "").startswith("/media/bob/")), None)
        if copy:
            break
        time.sleep(1)
    check("carol sees bob's copy in Jellyfin", copy is not None)
    if copy:
        _, body = api("carol reads bob's copy", 200, "GET", f"/JellyfinShare/Received/{copy}", carol)
        check("the copy is bob's, and carol may not return it", body and body.get("canReturn") is False
              and (body.get("by") or {}).get("name") == "bob", json.dumps(body))
        _, body = api("carol cannot return bob's copy from its page", 403, "DELETE", f"/JellyfinShare/Received/{copy}", carol)
    api("bob returns his copy", 200, "DELETE", f"/JellyfinShare/Borrows/{movie}", bob)
    check("returning restores carol's paused copy", not os.path.lexists(bob_link) and os.path.lexists(carol_link))
    api("carol returns hers", 200, "DELETE", f"/JellyfinShare/Borrows/{movie}", carol)
    check("carol's copy is gone", not os.path.lexists(carol_link))


def borrowing(base, s, alice_library, put_libraries, link, api):
    """Borrow, return and revoke through the plugin, against the real sidecar (2.3.0)."""
    print("== Borrowing", flush=True)
    alice, bob, movie, bob_id = s["alice"], s["bob"], s["movie"], s["users"]["bob"]
    _, body = api("a user with nothing lent reads the catalog", 200, "GET", "/JellyfinShare/Catalog", bob)
    check("the catalog is empty while nothing is lent", body == {"libraries": []}, json.dumps(body))
    code, body = put_libraries({alice_library: {"owners": [s["users"]["alice"]], "lend": True, "lendTo": [bob_id]}})
    alice_entry = next((l for l in body.get("libraries", []) if l["id"] == alice_library), {})
    check("administrator lends alice's library to bob", code == 200
          and [u["name"] for u in alice_entry.get("lendsTo", [])] == ["bob"], f"{code} {alice_entry.get('lendsTo')}")
    _, body = api("bob reads the catalog", 200, "GET", "/JellyfinShare/Catalog", bob)
    check("the catalog lists alice's library", body and [l["id"] for l in body["libraries"]] == [alice_library], json.dumps(body))
    _, body = api("bob reads a catalog page", 200, "GET", f"/JellyfinShare/Catalog/{alice_library}?startIndex=0&limit=10", bob)
    check("the page lists alice's movie, not received", body and [(i["id"], i["received"]) for i in body["items"]] == [(movie, False)],
          json.dumps(body))
    _, body = api("bob searches the catalog", 200, "GET", f"/JellyfinShare/Catalog/{alice_library}?search=nothing-matches", bob)
    check("a search without matches lists nothing", body and body["items"] == [], json.dumps(body))
    api("alice cannot borrow from her own library", 403, "GET", f"/JellyfinShare/Catalog/{alice_library}", alice)
    api("a malformed limit is refused by the sidecar", 400, "GET", f"/JellyfinShare/Catalog/{alice_library}?limit=0", bob)

    _, body = api("bob borrows the movie", 200, "PUT", f"/JellyfinShare/Borrows/{movie}", bob)
    check("borrowing creates the link", os.path.isdir(link) and body and body["borrowed"] is True, json.dumps(body))
    api("borrowing again is idempotent", 200, "PUT", f"/JellyfinShare/Borrows/{movie}", bob)
    _, body = api("alice reads the share state", 200, "GET", f"/JellyfinShare/Items/{movie}", alice)
    check("alice sees bob as a borrower", body and [(r["name"], r["shared"], r.get("borrowed")) for r in body["recipients"]]
          == [("bob", True, True)], json.dumps(body))
    copy = bob_copy(base, s)
    check("the borrowed copy appears in bob's library", copy is not None and copy != movie, f"{copy}")
    if copy:
        _, body = api("bob reads his copy's origin", 200, "GET", f"/JellyfinShare/Received/{copy}", bob)
        check("the copy is reported as borrowed", body and body["borrowed"] is True and body["from"] is None
              and body["library"]["id"] == alice_library, json.dumps(body))
        _, body = api("bob returns it from his copy", 200, "DELETE", f"/JellyfinShare/Received/{copy}", bob)
        check("returning removes the link", not os.path.lexists(link), json.dumps(body))
        check("the copy leaves bob's library", bob_copy(base, s, present=False) is None)
    _, body = api("alice's original is not something she received", 404, "GET", f"/JellyfinShare/Received/{movie}", alice)
    check("not_received carries its code", body and body.get("code") == "not_received", json.dumps(body))

    api("bob borrows again", 200, "PUT", f"/JellyfinShare/Borrows/{movie}", bob)
    _, body = api("bob returns by the lent item", 200, "DELETE", f"/JellyfinShare/Borrows/{movie}", bob)
    check("returning by the lent item removes the link", not os.path.lexists(link) and body and body["received"] is False, json.dumps(body))
    api("bob borrows once more", 200, "PUT", f"/JellyfinShare/Borrows/{movie}", bob)
    api("alice revokes the borrow with unshare", 200, "DELETE", f"/JellyfinShare/Items/{movie}/Shares/{bob_id}", alice)
    check("revoking removes the link", not os.path.lexists(link))

    put_libraries({alice_library: {"owners": [s["users"]["alice"]], "lend": True, "lendTo": []}})
    _, body = api("bob cannot borrow from a library lent to nobody", 403, "PUT", f"/JellyfinShare/Borrows/{movie}", bob)
    check("not_lendable carries its code", body and body.get("code") == "not_lendable", json.dumps(body))
    # Sidecar 3.5.0: an unlisted library lends only by item ID, e.g. from a Seerr link.
    code, _ = put_libraries({alice_library: {"owners": [s["users"]["alice"]], "lend": True, "lendUnlisted": True}})
    check("alice's library lends only through links", code == 200, f"{code}")
    _, body = api("bob reads the catalog of unlisted lending", 200, "GET", "/JellyfinShare/Catalog", bob)
    check("the catalog leaves the unlisted library out", body == {"libraries": []}, json.dumps(body))
    api("an unlisted library has no catalog page", 403, "GET", f"/JellyfinShare/Catalog/{alice_library}", bob)
    _, body = api("bob looks up the movie by its ID", 200, "GET", f"/JellyfinShare/Borrows/{movie}", bob)
    check("the lookup names the movie and offers Borrow", body and body["name"] and body["received"] is False, json.dumps(body))
    for name, unknown in (("an unknown ID", "0123456789abcdef" * 2), ("the empty ID, a folder in Jellyfin", "0" * 32)):
        _, body = api(f"{name} is not lendable", 403, "GET", f"/JellyfinShare/Borrows/{unknown}", bob)
        check(f"{name} answers not_lendable", body and body.get("code") == "not_lendable", json.dumps(body))
    put_libraries({alice_library: {"owners": [s["users"]["alice"]], "lend": False}})
    api("a library that does not lend gives no lookup", 403, "GET", f"/JellyfinShare/Borrows/{movie}", bob)
    code, _ = put_libraries({alice_library: {"owners": [s["users"]["alice"]], "lend": True}})
    check("alice's library lends to everyone, for the browser test", code == 200, f"{code}")
    return {"owners": [s["users"]["alice"]], "lend": True}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--url", required=True)
    parser.add_argument("--state", required=True)
    commands = parser.add_subparsers(dest="command", required=True)
    setup_parser = commands.add_parser("setup")
    setup_parser.add_argument("--sidecar-url", required=True)
    setup_parser.add_argument("--token", required=True)
    test_parser = commands.add_parser("test")
    test_parser.add_argument("--media", required=True)
    test_parser.add_argument("--sidecar-container", required=True)
    args = parser.parse_args()
    {"setup": setup, "test": test}[args.command](args)


if __name__ == "__main__":
    main()
