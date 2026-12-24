"""Deletion checks against a throwaway Jellyfin with writable media, the plugin and the sidecar. Run through
run-deletion.sh, once per link mode.

alice shares a movie and a series with bob, who may delete media. In symlink mode, deleting them in Jellyfin
would delete alice's files through the links, so the plugin must refuse; in hardlink mode it only removes
bob's copies and is allowed.

    python3 -I deletion.py <jellyfin url> <work dir> <sidecar url> <token> <symlink|hardlink>
It writes <work dir>/apikey once Jellyfin is set up, for the driver to start the sidecar with.
"""
import json
import os
import sys
import time
import urllib.parse

sys.dont_write_bytecode = True
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # python3 -I leaves the script directory out
import e2e  # noqa: E402
from e2e import PLUGIN_ID, call, check, login, request, set_access  # noqa: E402

base, work, sidecar_url, token, mode = sys.argv[1:6]
media = os.path.join(work, "media")
ALICE_EPISODE = os.path.join(media, "alice/shows/Show/Season 1/Show S01E01.mkv")
ALICE_MOVIE = os.path.join(media, "alice/movies/Film (2020)/Film (2020).mkv")

e2e.start_wizard(base)
call(base, "GET", "/Startup/User")
call(base, "POST", "/Startup/User", {"Name": "admin", "Password": "adminpw"})
call(base, "POST", "/Startup/Complete")
admin = login(base, "admin", "adminpw")
users = {n: call(base, "POST", "/Users/New", {"Name": n, "Password": n + "pw"}, admin)["Id"] for n in ("alice", "bob")}
for n in users:
    for kind, collection in (("movies", "movies"), ("shows", "tvshows")):
        query = urllib.parse.urlencode({"name": f"{n} {kind}", "collectionType": collection, "refreshLibrary": "false"})
        call(base, "POST", f"/Library/VirtualFolders?{query}",
             {"LibraryOptions": {"PathInfos": [{"Path": f"/media/{n}/{kind}"}]}}, admin)
folders = {f["Name"]: f["ItemId"] for f in call(base, "GET", "/Library/VirtualFolders", token=admin)}
for n, user_id in users.items():
    set_access(base, admin, user_id, [folders[f"{n} movies"], folders[f"{n} shows"]])
policy = call(base, "GET", f"/Users/{users['bob']}", token=admin)["Policy"]
policy.update(EnableContentDeletion=True)  # the setup the README advises against
call(base, "POST", f"/Users/{users['bob']}/Policy", policy, admin)
call(base, "POST", "/Auth/Keys?app=jfs-e2e-deletion", token=admin)
key = next(k["AccessToken"] for k in call(base, "GET", "/Auth/Keys", token=admin)["Items"] if k["AppName"] == "jfs-e2e-deletion")
call(base, "POST", f"/Plugins/{PLUGIN_ID}/Configuration",
     {"SidecarUrl": sidecar_url, "PluginToken": token, "InjectWebClient": False}, admin)
open(os.path.join(work, "apikey"), "w").write(key)

for _ in range(120):
    if call(base, "GET", "/JellyfinShare/Status", token=admin).get("Ready"):
        break
    time.sleep(1)
# Plugin API v2: libraries start not configured. Each user owns their own two; every PUT sends them all.
settings = {folders[f"{n} {kind}"].replace("-", "").lower(): {"owners": [users[n].replace("-", "").lower()]}
            for n in users for kind in ("movies", "shows")}


def put_settings():
    libraries = call(base, "GET", "/JellyfinShare/Libraries", token=admin)
    code, _, _ = request(base, "PUT", "/JellyfinShare/Libraries", token=admin, raw=json.dumps({
        "revision": libraries["revision"], "libraries": settings}).encode())
    return code


def hexid(item_id):
    return item_id.replace("-", "").lower()


def keep():
    """Sidecar 3.4.0: bob keeps a borrowed movie, which then outlives alice's original."""
    movies, shows = hexid(folders["alice movies"]), hexid(folders["alice shows"])
    settings[shows]["lend"] = True  # lent, keeping not allowed
    check("keep: alice's shows are lent without keeping", put_settings() == 200)
    code, _, raw = request(base, "PUT", f"/JellyfinShare/Borrows/{series['Id']}/Keep", token=bob)
    error = json.loads(raw).get("code") if raw and raw.startswith(b"{") else None
    check("keep: refused on a library without lendKeep", code == 403 and error == "not_keepable", f"{code} {error}")
    check("keep: the refusal leaves no borrow behind", not os.path.lexists(os.path.join(media, "bob/shows/Show")))

    settings[movies]["lendKeep"] = True
    check("keep: alice's movies allow keeping", put_settings() == 200)
    got = call(base, "GET", "/JellyfinShare/Libraries", token=admin)
    setting = next(lib["setting"] for lib in got["libraries"] if hexid(lib["id"]) == movies)
    check("keep: GET returns lendKeep", setting.get("lendKeep") is True, f"{setting}")
    code, _, raw = request(base, "PUT", f"/JellyfinShare/Borrows/{movie['Id']}/Keep", token=bob)
    kept = json.loads(raw).get("kept") if code == 200 else None
    check("keep: bob keeps the movie", code == 200 and kept in ("copying", "kept"), f"{code} {raw[:200]!r}")
    staged = set()
    for _ in range(120):
        staged |= {i["Path"] for i in items(bob, users["bob"], "Movie") if ".jellyfin-share-" in (i.get("Path") or "")}
        entry = next(i for i in call(base, "GET", f"/JellyfinShare/Catalog/{movies}", token=bob)["items"]
                     if i["id"] == hexid(movie["Id"]))
        if entry["kept"] != "copying":
            break
        time.sleep(0.5)
    check("keep: the copy completes", entry["kept"] == "kept", f"{entry}")
    folder = os.path.join(media, "bob/movies/Film (2020)")
    check("keep: bob's movie is a real directory", os.path.isdir(folder) and not os.path.islink(folder))

    def bob_movies():
        return [i for i in items(bob, users["bob"], "Movie") if (i.get("Path") or "").startswith("/media/bob/")]

    def plays(item):
        code, _, raw = request(base, "GET", f"/Videos/{item['Id']}/stream?static=true", token=bob)
        return code == 200 and len(raw) == 200000

    time.sleep(5)  # let Jellyfin act on the sidecar's "Modified" notice
    found = bob_movies()
    staged |= {i["Path"] for i in found if ".jellyfin-share-" in i["Path"]}
    check("keep: Jellyfin never listed the staging folder", not staged, f"{staged}")
    check("keep: bob sees one movie after the swap, and it plays", len(found) == 1 and plays(found[0]),
          f"{[i['Path'] for i in found]}")

    # Through Jellyfin: a folder emptied on disk is not dropped from a library left with no items.
    code, _, _ = request(base, "DELETE", f"/Items/{movie['Id']}", token=admin)
    check("keep: the admin deletes alice's original", code == 204 and not os.path.exists(ALICE_MOVIE), f"{code}")
    time.sleep(5)
    found = bob_movies()
    check("keep: bob's copy outlives the original and plays", len(found) == 1 and plays(found[0])
          and os.path.isdir(folder) and not os.path.islink(folder), f"{[i['Path'] for i in found]}")
    if found:
        received = call(base, "GET", f"/JellyfinShare/Received/{found[0]['Id']}", token=bob)
        check("keep: received says kept", received.get("kept") == "kept", f"{received}")
        code, _, _ = request(base, "DELETE", f"/JellyfinShare/Received/{found[0]['Id']}", token=bob)
        check("keep: returning deletes the kept copy", code == 200 and not os.path.lexists(folder), f"{code}")


check(f"{mode}: each user owns their libraries", put_settings() == 200)
call(base, "POST", "/Library/Refresh", token=admin)
alice, bob = login(base, "alice", "alicepw"), login(base, "bob", "bobpw")


def items(tok, user_id, types):
    return call(base, "GET", f"/Items?userId={user_id}&recursive=true&includeItemTypes={types}&fields=Path", token=tok)["Items"]


def wait_items(tok, user_id, types, prefix, count):
    for _ in range(120):
        found = [i for i in items(tok, user_id, types) if (i.get("Path") or "").startswith(prefix)]
        if len(found) >= count:
            return found
        time.sleep(1)
    sys.exit(f"Timed out waiting for {types} under {prefix}")


movie = wait_items(alice, users["alice"], "Movie", "/media/alice/", 1)[0]
series = wait_items(alice, users["alice"], "Series", "/media/alice/", 1)[0]
wait_items(alice, users["alice"], "Episode", "/media/alice/", 2)
for name, item in (("movie", movie), ("series", series)):
    code, _, _ = request(base, "PUT", f"/JellyfinShare/Items/{item['Id']}/Shares/{users['bob']}", token=alice)
    check(f"{mode}: alice shares the {name} with bob", code == 200, f"{code}")
links = [os.path.islink(os.path.join(media, p)) for p in ("bob/movies/Film (2020)", "bob/shows/Show")]
check(f"{mode}: the shares use {mode}s", links == ([True, True] if mode == "symlink" else [False, False]), f"{links}")
bob_movie = wait_items(bob, users["bob"], "Movie", "/media/bob/", 1)[0]
bob_episode = next(i for i in wait_items(bob, users["bob"], "Episode", "/media/bob/", 2) if "E01" in i["Path"])
bob_season = wait_items(bob, users["bob"], "Season", "/media/bob/", 1)[0]


def delete(path):
    code, _, raw = request(base, "DELETE", path, token=bob)
    body = json.loads(raw) if raw and raw.startswith(b"{") else {}
    return code, body.get("code")


if mode == "symlink":
    for name, path in (("episode", f"/Items/{bob_episode['Id']}"), ("season", f"/Items/{bob_season['Id']}"),
                       ("movie", f"/Items/{bob_movie['Id']}"), ("items in bulk", f"/Items?ids={bob_episode['Id']},{bob_movie['Id']}")):
        code, error = delete(path)
        check(f"symlink: deleting the shared {name} is refused", code == 403 and error == "shared_item_protected", f"{code} {error}")
    check("symlink: alice's files are intact", os.path.isfile(ALICE_EPISODE) and os.path.isfile(ALICE_MOVIE))
    check("symlink: bob still has the shares", os.path.islink(os.path.join(media, "bob/shows/Show"))
          and os.path.islink(os.path.join(media, "bob/movies/Film (2020)")))
    code, _, _ = request(base, "POST", f"/UserFavoriteItems/{bob_episode['Id']}", token=bob)
    code2, _, _ = request(base, "DELETE", f"/UserFavoriteItems/{bob_episode['Id']}", token=bob)
    check("symlink: other requests on shared items still work", code == 200 and code2 == 200, f"{code} {code2}")
else:
    code, _ = delete(f"/Items/{bob_episode['Id']}")
    check("hardlink: deleting the shared episode removes bob's copy", code == 204
          and not os.path.exists(os.path.join(media, "bob/shows/Show/Season 1/Show S01E01.mkv")), f"{code}")
    check("hardlink: alice's episode is intact", os.path.isfile(ALICE_EPISODE))

for name, item in (("movie", movie), ("series", series)):
    code, _, _ = request(base, "DELETE", f"/JellyfinShare/Items/{item['Id']}/Shares/{users['bob']}", token=alice)
    check(f"{mode}: alice unshares the {name}", code == 200, f"{code}")
if mode == "symlink":
    # A borrow is a symlink copy that bob made himself: the same protection applies.
    settings[folders["alice movies"].replace("-", "").lower()]["lend"] = True
    code = put_settings()
    check("symlink: alice's movies are lent", code == 200, f"{code}")
    bob_movies = lambda: [i for i in items(bob, users["bob"], "Movie") if (i.get("Path") or "").startswith("/media/bob/")]
    for _ in range(120):  # the unshared movie leaves bob's library first
        if not bob_movies():
            break
        time.sleep(1)
    code, _, _ = request(base, "PUT", f"/JellyfinShare/Borrows/{movie['Id']}", token=bob)
    check("symlink: bob borrows the movie", code == 200 and os.path.islink(os.path.join(media, "bob/movies/Film (2020)")), f"{code}")
    borrowed = wait_items(bob, users["bob"], "Movie", "/media/bob/", 1)[0]
    code, error = delete(f"/Items/{borrowed['Id']}")
    check("symlink: deleting the borrowed movie is refused", code == 403 and error == "shared_item_protected", f"{code} {error}")
    check("symlink: alice's movie is intact after the borrow", os.path.isfile(ALICE_MOVIE))
    code, _, _ = request(base, "DELETE", f"/JellyfinShare/Borrows/{movie['Id']}", token=bob)
    check("symlink: bob returns the movie", code == 200 and not os.path.lexists(os.path.join(media, "bob/movies/Film (2020)")), f"{code}")

check(f"{mode}: alice's files are intact at the end", os.path.isfile(ALICE_EPISODE) and os.path.isfile(ALICE_MOVIE))
if mode == "symlink":
    keep()  # last: it deletes alice's movie
sys.exit(1 if e2e.failures else 0)
