"""End-to-end checks against a throwaway Jellyfin with the plugin and a sidecar. Run through run.sh.

setup: completes the startup wizard, creates alice and bob with one personal movie library each, an API key
for the sidecar, and the plugin configuration. Prints the API key.
test: checks the plugin's endpoints, library ownership settings, the Web client injection, and refresh notifications on user and library
changes. Exits with status 1 if any check fails.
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
    check("sidecar reachable and ready", status.get("Ready") is True and status.get("ApiVersion") == 1, json.dumps(status))

    print("== Sharing API", flush=True)

    def api(name, want, method, path, token):
        code, headers, raw = request(base, method, path, token=token)
        body = json.loads(raw) if raw and headers.get_content_type() == "application/json" else None
        check(name, code == want, f"{code} {raw[:120].decode(errors='replace')}")
        return headers, body

    headers, body = api("owner reads the share state", 200, "GET", f"/JellyfinShare/Items/{movie}", alice)
    check("share state is not cached", headers.get("Cache-Control") == "no-store")
    check("bob is a recipient, not shared", body and body["recipients"] == [{"id": bob_id, "name": "bob", "shared": False}])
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

    print("== Library ownership", flush=True)
    code, headers, raw = request(base, "GET", "/JellyfinShare/Libraries", token=admin)
    libraries = json.loads(raw) if code == 200 else {}
    by_name = {l["name"]: l for l in libraries.get("libraries", [])}
    check("administrator reads the libraries", code == 200 and sorted(by_name) == ["alice movies", "bob movies"]
          and headers.get("Cache-Control") == "no-store", f"{code} {sorted(by_name)}")
    check("each personal library is owned automatically by its user",
          [o["name"] for o in by_name.get("alice movies", {}).get("owners", [])] == ["alice"]
          and [o["name"] for o in by_name.get("bob movies", {}).get("owners", [])] == ["bob"]
          and all(not l["problems"] for l in by_name.values()), json.dumps({n: l["problems"] for n, l in by_name.items()}))
    api("other users cannot read library settings", 403, "GET", "/JellyfinShare/Libraries", alice)

    def put_libraries(settings):
        code, _, raw = request(base, "PUT", "/JellyfinShare/Libraries", token=admin, raw=json.dumps(
            {"revision": libraries["revision"], "libraries": settings}).encode())
        body = json.loads(raw) if raw else {}
        if code == 200:
            libraries["revision"] = body["revision"]
        return code, body

    if by_name:
        bob_library = by_name["bob movies"]["id"]
        code, _, raw = request(base, "POST", "/JellyfinShare/Libraries/Preview", token=admin, raw=json.dumps(
            {"libraries": {bob_library: {"mode": "none", "receive": False}}}).encode())
        preview = {l["name"]: l for l in json.loads(raw).get("libraries", [])} if code == 200 else {}
        check("a preview shows the effect of unsaved settings", code == 200
              and preview.get("bob movies", {}).get("owners") == [] and preview["bob movies"]["receivesFor"] == [],
              f"{code} {raw[:200]!r}")
        _, _, raw = request(base, "GET", "/JellyfinShare/Libraries", token=admin)
        after = json.loads(raw)
        check("a preview saves nothing", after["revision"] == libraries["revision"] and all(
            l["setting"] == {"mode": "auto", "receive": True} for l in after["libraries"]), json.dumps(after)[:200])
        api("other users cannot preview library settings", 403, "POST", "/JellyfinShare/Libraries/Preview", alice)
        code, body = put_libraries({bob_library: {"mode": "auto", "receive": False}})
        check("administrator saves library settings", code == 200, f"{code} {body}")
        _, body = api("owner reads the share state", 200, "GET", f"/JellyfinShare/Items/{movie}", alice)
        check("a library that does not receive takes its user off the recipients", body and body["recipients"] == [], json.dumps(body))
        code, body = put_libraries({bob_library: {"mode": "auto", "receiveFrom": [bob_id]}})
        _, item = api("owner reads the share state", 200, "GET", f"/JellyfinShare/Items/{movie}", alice)
        check("a library that receives only from other users is not offered to alice", code == 200 and item
              and item["recipients"] == [] and "users" in body, f"{code} {json.dumps(item)}")
        code, body = put_libraries({bob_library: {"mode": "auto", "receiveFrom": [alice_id]}})
        bob_entry = next((l for l in body.get("libraries", []) if l["id"] == bob_library), {})
        _, item = api("owner reads the share state", 200, "GET", f"/JellyfinShare/Items/{movie}", alice)
        check("a library that receives from alice is offered, and says so", code == 200 and item
              and [r["name"] for r in item["recipients"]] == ["bob"]
              and bob_entry.get("receivesFor") == [{"id": bob_id, "name": "bob", "from": [{"id": alice_id, "name": "alice"}]}],
              json.dumps(bob_entry.get("receivesFor")))
        code, _ = put_libraries({})
        check("library settings go back to the defaults", code == 200, f"{code}")
        code, _, raw = request(base, "PUT", "/JellyfinShare/Libraries", token=admin, raw=json.dumps(
            {"revision": libraries["revision"] - 1, "libraries": {}}).encode())
        check("a stale revision is refused", code == 409 and json.loads(raw).get("code") == "conflict", f"{code}")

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
        return (logs.stdout + logs.stderr).count("POST /plugin/v1/refresh")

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

    def give_access():
        folders = {f["Name"]: f["ItemId"] for f in call(base, "GET", "/Library/VirtualFolders", token=admin)}
        set_access(base, admin, carol["id"], [folders["carol movies"]])

    step("library access changed", give_access, ["bob", "carol"])

    def burst():
        for _ in range(5):
            policy = call(base, "GET", f"/Users/{carol['id']}", token=admin)["Policy"]
            policy["EnableContentDeletion"] = not policy.get("EnableContentDeletion", False)
            call(base, "POST", f"/Users/{carol['id']}/Policy", policy, admin)

    step("burst of 5 user updates", burst, ["bob", "carol"])
    step("library removed", lambda: call(base, "DELETE", "/Library/VirtualFolders?" + urllib.parse.urlencode(
        {"name": "carol movies", "refreshLibrary": "true"}), token=admin), ["bob"])
    step("user deleted", lambda: call(base, "DELETE", f"/Users/{carol['id']}", token=admin), ["bob"])

    sys.exit(1 if failures else 0)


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
