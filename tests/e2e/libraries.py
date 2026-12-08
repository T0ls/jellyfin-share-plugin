"""End-to-end checks of the library ownership routes against a throwaway Jellyfin and fake_sidecar.py.
Run through run-libraries.sh.

setup: completes the startup wizard, creates the user carol, and configures the plugin.
test: checks /JellyfinShare/Libraries through Jellyfin. Leaves "Shows Bob" owned by a user without access,
for the browser test. Exits with status 1 if any check fails.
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
FAMILY, MOVIES_ALICE, SHOWS_BOB = "1" * 32, "2" * 32, "3" * 32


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

    def put(token, body, content_type="application/json"):
        raw = body if isinstance(body, str) else json.dumps(body)
        code, headers, data = request(base, "PUT", "/JellyfinShare/Libraries", token=token, raw=raw.encode(),
                                      headers={"Content-Type": content_type})
        return code, headers, data

    def parsed(data):
        try:
            return json.loads(data)
        except ValueError:
            return None

    print("== Library settings API", flush=True)
    code, headers, data = request(base, "GET", "/JellyfinShare/Libraries", token=admin)
    body = parsed(data) or {}
    check("administrator reads the libraries", code == 200 and body.get("revision") == 1
          and [l["name"] for l in body.get("libraries", [])] == ["Family Movies", "Movies Alice", "Shows Bob"], f"{code}")
    check("libraries are not cached", headers.get("Cache-Control") == "no-store")
    code, _, _ = request(base, "GET", "/JellyfinShare/Libraries", token=carol)
    check("other users cannot read them", code == 403, f"{code}")
    code, _, _ = put(carol, {"revision": 1, "libraries": {}})
    check("other users cannot change them", code == 403, f"{code}")
    code, _, _ = request(base, "GET", "/JellyfinShare/Libraries")
    check("no session", code == 401, f"{code}")

    code, _, data = put(admin, {"revision": 1, "libraries": {FAMILY: {"mode": "bogus"}}})
    check("malformed settings: 400 invalid_request from the sidecar", code == 400 and (parsed(data) or {}).get("code") == "invalid_request", f"{code}")
    code, _, data = put(admin, {"revision": 0, "libraries": {}})
    check("stale revision: 409 conflict", code == 409 and (parsed(data) or {}).get("code") == "conflict", f"{code}")
    code, _, _ = put(admin, "{}", "text/plain")
    check("only JSON bodies are accepted", code == 415, f"{code}")

    raw = '{"revision": 1, "libraries": {"%s": {"mode": "user", "userId": "%s"}}}' % (
        "33333333-3333-3333-3333-333333333333", "AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA")
    code, _, data = put(admin, raw)
    body = parsed(data) or {}
    shows = next((l for l in body.get("libraries", []) if l["id"] == SHOWS_BOB), {})
    check("valid settings are saved", code == 200 and body.get("revision") == 2
          and shows.get("setting") == {"mode": "user", "userId": ALICE, "receive": True}, f"{code} {shows.get('setting')}")
    check("a setting that cannot apply is reported", [p["code"] for p in shows.get("problems", [])] == ["owner_without_access"])
    last = fake_state(args.sidecar_container)["puts"][-1]
    check("the body reaches the sidecar unchanged, without a user", last["body"] == raw and last["userId"] is None
          and last["contentType"].startswith("application/json"), json.dumps(last))

    code, _, data = put(admin, {"revision": 2, "libraries": {MOVIES_ALICE: {"mode": "auto", "receive": False, "receiveFrom": [BOB]}}})
    check("receiveFrom without receiving: 400 invalid_request from the sidecar",
          code == 400 and (parsed(data) or {}).get("code") == "invalid_request", f"{code}")
    # Leaves "Movies Alice" receiving only from a user who no longer exists, for the browser test.
    code, _, data = put(admin, {"revision": 2, "libraries": {
        SHOWS_BOB: {"mode": "user", "userId": ALICE}, MOVIES_ALICE: {"mode": "auto", "receiveFrom": [GONE]}}})
    body = parsed(data) or {}
    movies = next((l for l in body.get("libraries", []) if l["id"] == MOVIES_ALICE), {})
    check("chosen senders are saved and reported", code == 200 and movies.get("setting", {}).get("receiveFrom") == [GONE]
          and movies.get("receivesFor") == [] and [u["name"] for u in body.get("users", [])] == ["Admin", "Alice", "Bob"],
          f"{code} {movies.get('setting')} {movies.get('receivesFor')}")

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
