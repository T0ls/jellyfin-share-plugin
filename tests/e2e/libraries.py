"""End-to-end checks of the library ownership routes against a throwaway Jellyfin and fake_sidecar.py.
Run through run-libraries.sh.

setup: completes the startup wizard, creates the user carol, and configures the plugin.
test: checks /JellyfinShare/Libraries through Jellyfin (plugin API v2: owners, unconfigured libraries, lending),
the forwarding of the borrowing routes, and what the plugin says when the sidecar is too old or too new. Leaves
settings for the browser test (see the end of test). Exits with status 1 if any check fails.
state: prints the fake sidecar's state (read inside its container).
"""
import argparse
import json
import os
import subprocess
import sys

sys.dont_write_bytecode = True
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # python3 -I leaves the script directory out
from e2e import call, check, login, request, PLUGIN_ID
import e2e

ALICE, BOB, GONE = "a" * 32, "b" * 32, "d" * 32
FAMILY, MOVIES_ALICE, SHOWS_BOB, MOVIES_BOB = "1" * 32, "2" * 32, "3" * 32, "4" * 32


def fake_state(container):
    out = subprocess.run(["docker", "exec", container, "python3", "-c",
                          "import urllib.request; print(urllib.request.urlopen('http://127.0.0.1:8000/test/state').read().decode())"],
                         capture_output=True, text=True, check=True).stdout
    return json.loads(out)


def setup(args):
    base = args.url
    e2e.start_wizard(base)
    call(base, "GET", "/Startup/User")
    call(base, "POST", "/Startup/User", {"Name": "admin", "Password": "adminpw"})
    call(base, "POST", "/Startup/Complete")
    admin = login(base, "admin", "adminpw")
    call(base, "POST", "/Users/New", {"Name": "carol", "Password": "carolpw"}, admin)
    call(base, "POST", f"/Plugins/{PLUGIN_ID}/Configuration",
         {"SidecarUrl": args.sidecar_url, "PluginToken": args.token, "InjectWebClient": False}, admin)
    json.dump({"admin": admin, "carol": login(base, "carol", "carolpw")}, open(args.state, "w"))


def test(args):
    base = args.url
    s = json.load(open(args.state))
    admin, carol = s["admin"], s["carol"]

    def put(token, body, content_type="application/json", path="/JellyfinShare/Libraries", method="PUT"):
        raw = body if isinstance(body, str) else json.dumps(body)
        return request(base, method, path, token=token, raw=raw.encode(), headers={"Content-Type": content_type})

    def parsed(data):
        try:
            return json.loads(data)
        except ValueError:
            return None

    def entry(body, library):
        return next((l for l in (body or {}).get("libraries", []) if l["id"] == library), {})

    def fake(path):
        subprocess.run(["docker", "exec", args.sidecar_container, "python3", "-c",
                        f"import urllib.request; urllib.request.urlopen(urllib.request.Request('http://127.0.0.1:8000{path}', method='POST'))"],
                       check=True, capture_output=True)

    print("== Library settings API (v2)", flush=True)
    code, headers, data = request(base, "GET", "/JellyfinShare/Libraries", token=admin)
    body = parsed(data) or {}
    check("administrator reads the libraries", code == 200 and body.get("revision") == 1
          and [l["name"] for l in body.get("libraries", [])] == ["Family Movies", "Movies Alice", "Movies Bob", "Shows Bob"], f"{code}")
    check("libraries are not cached", headers.get("Cache-Control") == "no-store")
    check("a library without settings is not configured, with a suggested owner",
          entry(body, SHOWS_BOB).get("setting") is None and entry(body, SHOWS_BOB).get("suggestedOwners") == [BOB]
          and [p["code"] for p in entry(body, SHOWS_BOB).get("problems", [])] == ["unconfigured"], json.dumps(entry(body, SHOWS_BOB))[:200])
    code, _, _ = request(base, "GET", "/JellyfinShare/Libraries", token=carol)
    check("other users cannot read them", code == 403, f"{code}")
    code, _, _ = put(carol, {"revision": 1, "libraries": {}})
    check("other users cannot change them", code == 403, f"{code}")
    code, _, _ = request(base, "GET", "/JellyfinShare/Libraries")
    check("no session", code == 401, f"{code}")

    code, _, data = put(admin, {"revision": 1, "libraries": {FAMILY: {"receive": True}}})
    check("a setting without owners: 400 invalid_request from the sidecar", code == 400 and (parsed(data) or {}).get("code") == "invalid_request", f"{code}")
    code, _, data = put(admin, {"revision": 1, "libraries": {FAMILY: {"mode": "auto", "owners": []}}})
    check("a v1 mode is refused: 400 invalid_request", code == 400 and (parsed(data) or {}).get("code") == "invalid_request", f"{code}")
    code, _, data = put(admin, {"revision": 0, "libraries": {}})
    check("stale revision: 409 conflict", code == 409 and (parsed(data) or {}).get("code") == "conflict", f"{code}")
    code, _, _ = put(admin, "{}", "text/plain")
    check("only JSON bodies are accepted", code == 415, f"{code}")

    raw = ('{"revision": 1, "libraries": {"%s": {"owners": ["AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA"]}, '
           '"%s": {"owners": ["%s"], "lend": true, "lendTo": ["%s"]}, "%s": {"owners": ["%s"]}}}') % (
        "33333333-3333-3333-3333-333333333333", MOVIES_ALICE, ALICE, BOB, MOVIES_BOB, BOB)
    code, _, data = put(admin, raw)
    body = parsed(data) or {}
    shows = entry(body, SHOWS_BOB)
    check("valid settings are saved", code == 200 and body.get("revision") == 2
          and shows.get("setting") == {"owners": [ALICE], "receive": True, "lend": False}, f"{code} {shows.get('setting')}")
    check("an owner without access is reported", [p["code"] for p in shows.get("problems", [])] == ["owner_without_access"])
    check("a library left out becomes not configured", entry(body, FAMILY).get("setting") is None)
    alice_entry = entry(body, MOVIES_ALICE)
    check("lending reports its borrowers", [u["name"] for u in alice_entry.get("lendsTo", [])] == ["Bob"]
          and {b["name"]: b["reason"] for b in alice_entry.get("borrowers", [])} == {"Admin": "opens_library", "Alice": "opens_library", "Bob": None},
          json.dumps(alice_entry.get("borrowers")))
    last = fake_state(args.sidecar_container)["puts"][-1]
    check("the body reaches the sidecar unchanged, without a user", last["body"] == raw and last["userId"] is None
          and last["contentType"].startswith("application/json"), json.dumps(last))

    code, _, data = put(admin, {"libraries": {FAMILY: {"owners": [ALICE, BOB]}}}, path="/JellyfinShare/Libraries/Preview", method="POST")
    body = parsed(data) or {}
    check("a preview configures a library without saving", code == 200 and [u["name"] for u in entry(body, FAMILY).get("owners", [])] == ["Alice", "Bob"]
          and fake_state(args.sidecar_container)["revision"] == 2, f"{code}")

    # Leaves the settings for the browser test: Family Movies and Shows Bob not configured (Shows Bob with a
    # suggested owner), Movies Alice receiving only from a user who no longer exists, and Movies Bob owned by a
    # user without access, so Bob owns no movie library.
    code, _, data = put(admin, {"revision": 2, "libraries": {
        MOVIES_ALICE: {"owners": [ALICE], "receiveFrom": [GONE]}, MOVIES_BOB: {"owners": [ALICE]}}})
    movies = entry(parsed(data), MOVIES_ALICE)
    check("chosen senders are saved and reported", code == 200 and movies.get("setting", {}).get("receiveFrom") == [GONE]
          and movies.get("receivesFor") == [], f"{code} {movies.get('setting')} {movies.get('receivesFor')}")

    print("== Borrowing routes (v2)", flush=True)
    carol_id = call(base, "GET", "/Users/Me", token=carol)["Id"].replace("-", "").lower()
    item = "0123456789ABCDEF0123456789ABCDEF"
    dashed_library = "22222222-2222-2222-2222-222222222222"
    routes = [
        ("catalog", "GET", "/JellyfinShare/Catalog", 200, "/plugin/v2/catalog"),
        ("a catalog page, with only the documented parameters", "GET",
         f"/JellyfinShare/Catalog/{dashed_library}?search=Am%C3%A9lie%20%26%20co&startIndex=50&limit=25&userId=x&fields=y", 200,
         f"/plugin/v2/catalog/{MOVIES_ALICE}?search=Am%C3%A9lie%20%26%20co&startIndex=50&limit=25"),
        ("a library not lent: 403 not_lendable", "GET", f"/JellyfinShare/Catalog/{FAMILY}", 403, f"/plugin/v2/catalog/{FAMILY}"),
        ("borrowing what another user's copy shows: 409 already_visible", "PUT", f"/JellyfinShare/Borrows/{item}", 409,
         f"/plugin/v2/borrows/{item.lower()}"),
        ("return by the lent item", "DELETE", f"/JellyfinShare/Borrows/{item}", 200, f"/plugin/v2/borrows/{item.lower()}"),
        ("an item not received: 404 not_received", "GET", f"/JellyfinShare/Received/{item}", 404, f"/plugin/v2/received/{item.lower()}"),
        ("returning a copy the user may not remove: 403 not_owner", "DELETE", f"/JellyfinShare/Received/{item}", 403,
         f"/plugin/v2/received/{item.lower()}"),
    ]
    for name, method, path, want, forwarded in routes:
        before = len(fake_state(args.sidecar_container)["borrowing"])
        code, headers, data = request(base, method, path, token=carol)
        seen = fake_state(args.sidecar_container)["borrowing"][before:]
        check(f"any user: {name}", code == want and seen == [{"method": method, "path": forwarded, "userId": carol_id}]
              and headers.get("Cache-Control") == "no-store" and (code < 400 or "code" in (parsed(data) or {})), f"{code} {seen}")
    code, _, _ = request(base, "GET", "/JellyfinShare/Catalog")
    check("borrowing needs a session", code == 401, f"{code}")

    print("== Owner editing and personal settings (3.1.0)", flush=True)
    body = parsed(request(base, "GET", "/JellyfinShare/Libraries", token=admin)[2]) or {}
    check("the libraries report ownerEditing and viewers", body.get("ownerEditing") is True
          and [u["name"] for u in entry(body, FAMILY).get("viewers", [])] == ["Alice", "Bob"], json.dumps(entry(body, FAMILY).get("viewers")))
    settings = {l["id"]: l["setting"] for l in body.get("libraries", []) if l["setting"]}
    code, _, data = put(admin, {"revision": body.get("revision"), "ownerEditing": False, "libraries": settings})
    check("administrator turns owner editing off", code == 200 and (parsed(data) or {}).get("ownerEditing") is False
          and fake_state(args.sidecar_container)["ownerEditing"] is False, f"{code}")
    before = len(fake_state(args.sidecar_container)["me"])
    code, headers, data = request(base, "GET", "/JellyfinShare/Me", token=carol)
    check("any user reads their settings", code == 200 and (parsed(data) or {}).get("canEdit") is False
          and headers.get("Cache-Control") == "no-store", f"{code} {data[:120]!r}")
    code, _, data = put(carol, '{"showControls": false}', path="/JellyfinShare/Me/Preferences")
    check("any user saves their preferences", code == 200 and (parsed(data) or {}).get("showControls") is False, f"{code}")
    code, _, data = request(base, "GET", "/JellyfinShare/Me/Preferences", token=carol)
    check("and reads them back", code == 200 and (parsed(data) or {}).get("showControls") is False, f"{code}")
    raw = '{"revision": 1, "libraries": {"%s": {"lend": true}}}' % MOVIES_ALICE
    code, _, data = put(carol, raw, path="/JellyfinShare/Me/Libraries")
    check("with owner editing off: 403 owner_editing_disabled", code == 403 and (parsed(data) or {}).get("code") == "owner_editing_disabled", f"{code}")
    code, _, data = put(carol, raw, path="/JellyfinShare/Me/Libraries/Preview", method="POST")
    check("previews too", code == 403 and (parsed(data) or {}).get("code") == "owner_editing_disabled", f"{code}")
    seen = fake_state(args.sidecar_container)["me"][before:]
    check("the /me routes reach the sidecar as the user, with the bodies unchanged",
          [(r["method"], r["path"], r["userId"]) for r in seen] == [
              ("GET", "/plugin/v2/me", carol_id), ("PUT", "/plugin/v2/me/preferences", carol_id),
              ("GET", "/plugin/v2/me/preferences", carol_id), ("PUT", "/plugin/v2/me/libraries", carol_id),
              ("POST", "/plugin/v2/me/libraries/preview", carol_id)]
          and seen[3]["body"] == raw and seen[1]["body"] == '{"showControls": false}', json.dumps(seen)[:300])
    body = parsed(request(base, "GET", "/JellyfinShare/Libraries", token=admin)[2]) or {}
    code, _, _ = put(admin, {"revision": body.get("revision"), "ownerEditing": True, "libraries": settings})
    code, _, data = put(carol, raw, path="/JellyfinShare/Me/Libraries")
    check("with owner editing on, a library the user does not own: 403 not_owner", code == 403 and (parsed(data) or {}).get("code") == "not_owner", f"{code}")
    put(carol, '{"showControls": true}', path="/JellyfinShare/Me/Preferences")
    code, _, _ = request(base, "GET", "/JellyfinShare/Me")
    check("personal settings need a session", code == 401, f"{code}")
    fake("/test/v30")
    body = parsed(request(base, "GET", "/JellyfinShare/Libraries", token=admin)[2]) or {}
    code, _, data = put(admin, {"revision": body.get("revision"), "ownerEditing": True, "libraries": settings})
    check("3.0.0: no ownerEditing, and sending it answers 400", "ownerEditing" not in body
          and code == 400 and (parsed(data) or {}).get("code") == "invalid_request", f"{code}")
    code, _, data = request(base, "GET", "/JellyfinShare/Me", token=carol)
    check("3.0.0: the personal settings answer 404 not_found", code == 404 and (parsed(data) or {}).get("code") == "not_found", f"{code}")
    fake("/test/v31")

    print("== Sidecar versions", flush=True)
    for mode, want_status, want_code, advice in (
            ("too-old", 404, "not_found", "Update jellyfin-share to 3.0.0 or later."),
            ("gone", 410, "api_version_unsupported", "Update the Jellyfin Share plugin.")):
        fake(f"/test/{mode}")
        status = call(base, "GET", "/JellyfinShare/Status", token=admin)
        check(f"{mode}: the connection test says what to update", status.get("Reachable") is True and status.get("Ready") is False
              and (status.get("Error") or "").endswith(advice), json.dumps(status))
        code, _, data = request(base, "GET", "/JellyfinShare/Libraries", token=admin)
        check(f"{mode}: the libraries answer {want_status} {want_code}", code == want_status and (parsed(data) or {}).get("code") == want_code, f"{code}")
        code, _, data = request(base, "GET", "/JellyfinShare/Catalog", token=carol)
        check(f"{mode}: the borrowing routes answer {want_status} {want_code}", code == want_status and (parsed(data) or {}).get("code") == want_code, f"{code}")
    fake("/test/normal")

    sys.exit(1 if e2e.failures else 0)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--url", required=True)
    parser.add_argument("--state", required=True)
    commands = parser.add_subparsers(dest="command", required=True)
    setup_parser = commands.add_parser("setup")
    setup_parser.add_argument("--sidecar-url", required=True)
    setup_parser.add_argument("--token", required=True)
    test_parser = commands.add_parser("test")
    test_parser.add_argument("--sidecar-container", required=True)
    state_parser = commands.add_parser("state")
    state_parser.add_argument("--sidecar-container", required=True)
    args = parser.parse_args()
    if args.command == "state":
        print(json.dumps(fake_state(args.sidecar_container)))
    else:
        {"setup": setup, "test": test}[args.command](args)


if __name__ == "__main__":
    main()
