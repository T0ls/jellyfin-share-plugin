# Jellyfin Plugin - Jellyfin Share

The Jellyfin Share plugin lets Jellyfin users share movies and series from their personal library with other users, straight from Jellyfin Web. It works together with the [jellyfin-share](https://github.com/T0ls/jellyfin-share) sidecar: the plugin integrates sharing into Jellyfin, while the sidecar remains the only component with write access to media and performs the filesystem operations, so Jellyfin can keep its media mounts read-only.

Mounting media read-only for Jellyfin is recommended, not required. The plugin also protects setups where Jellyfin can write to media: see [Deletion protection](#deletion-protection).

Since jellyfin-share 2.0.0 the plugin is the only way to use it: the sidecar's session-token API under `/jellyfin-share/api/` and the reverse proxy in front of Jellyfin are gone. The sidecar still serves the Web client, `/jellyfin-share/client.js`, which the plugin loads into Jellyfin Web.

<p align="center">
  <img src="https://img.shields.io/github/last-commit/T0ls/jellyfin-share-plugin/master?logo=semantic-release&logoColor=white&label=Last%20Updated&labelColor=black&color=AA5CC3&cacheSeconds=3600" alt="Last Updated">
  <img src="https://img.shields.io/github/v/release/T0ls/jellyfin-share-plugin?logo=github&label=Release&labelColor=black&color=00A4DC&cacheSeconds=3600" alt="Latest Release">
  <img src="https://img.shields.io/badge/Jellyfin%20Version-12.4-AA5CC3?logo=jellyfin&logoColor=00A4DC&labelColor=black" alt="Jellyfin Version">
  <br><br>
  <img src="https://img.shields.io/github/downloads/T0ls/jellyfin-share-plugin/total?label=Downloads&labelColor=black&color=00A4DC&cacheSeconds=600" alt="Downloads">
  <img src="https://img.shields.io/github/license/T0ls/jellyfin-share-plugin?label=License&labelColor=black&color=AA5CC3" alt="License">
  <br><br>
  <img alt="Jellyfin Share" src="images/jellyfin-share.png" width="80%">
</p>

**Status: early setup.** The plugin currently provides:

- **Sidecar URL**, **Plugin token** and **Load the sharing client in Jellyfin Web** settings in **Dashboard → Plugins → Jellyfin Share**;
- a **Test connection** button, backed by `GET /JellyfinShare/Status` (administrators only), which checks the token against the sidecar's plugin API and reports whether the sidecar is ready;
- sharing endpoints served by Jellyfin itself, described below, which the Web client uses;
- automatic loading of the Web client, served through Jellyfin: no loader script to paste and no reverse proxy;
- immediate sidecar updates when users, their library access, or libraries change;
- **Library ownership** settings: who can share from each movie and series library, and which libraries receive shares.

## Requirements

- Jellyfin 12.4 or later
- A running jellyfin-share sidecar reachable from the Jellyfin server, version 2.0.0 or later. With 1.x sidecars sharing works, but the library ownership settings are unavailable. Previews of unsaved library settings need 2.1.0, choosing whom a library receives shares from needs 2.2.0, and borrowing needs 2.3.0

## Build

The build needs the .NET 10 SDK. Without a local SDK, use the official container:

```sh
docker run --rm -v "$PWD":/src:z -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet build -c Release
```

The plugin is `Jellyfin.Plugin.JellyfinShare/bin/Release/net10.0/Jellyfin.Plugin.JellyfinShare.dll`.

## Test

Unit tests cover the sidecar client, the endpoints' error handling, the Web client injection, and refresh notifications. They run in CI:

```sh
docker run --rm -v "$PWD":/src:z -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet test -c Release
```

`tests/e2e/run.sh` runs the plugin against a real Jellyfin and sidecar in throwaway containers, without a reverse proxy: sharing and borrowing through the API, the injected Web client, refresh notifications on user and library changes, and, when Chrome or Chromium and Node.js are installed, the sharing and borrowing dialogs in headless Chrome (share and unshare, borrow from the catalog, return from the borrowed copy, and revoke a borrow). It needs Docker, Python 3, and a jellyfin-share checkout (`SIDECAR_DIR`, by default `../jellyfin-share`). It uses host port 18096 (`PORT`) and removes its containers at exit.

`tests/e2e/run-deletion.sh` runs Jellyfin with writable media and the sidecar from the jellyfin-share checkout, once with symlinks and once with hardlinks: deleting a symlink share or borrow in Jellyfin must be refused and leave the owner's files intact, while deleting a hardlink share only removes the recipient's copy.

`tests/e2e/run-libraries.sh` tests the library ownership settings page in headless Chrome against `tests/e2e/fake_sidecar.py`, a stand-in that implements the plugin API's library routes on fixed users and libraries, including previews of unsaved settings, lending, saves that conflict with another administrator's, and sidecars without lending. It also checks that the borrowing endpoints forward to the sidecar as the signed-in user. It needs Docker and Python 3, and Chrome or Chromium and Node.js for the page.

## Install

1. In **Dashboard → Plugins → Repositories**, add a repository with the URL `https://github.com/T0ls/jellyfin-share-plugin/releases/latest/download/manifest.json`.
2. In **Dashboard → Plugins → Catalog**, install **Jellyfin Share**, then restart Jellyfin.
3. In **Dashboard → Plugins → Jellyfin Share**, set the sidecar URL, for example `http://jellyfin-share:8000`, and the plugin token (see [Sidecar token](#sidecar-token)), save, and select **Test connection**.

Updates appear in the catalog like those of other plugins. Third-party plugins run with the full privileges of the Jellyfin server.

### Install manually

1. Create `plugins/JellyfinShare_0.7.0.0/` in the Jellyfin configuration directory, `/config` in the official Docker image.
2. Copy `Jellyfin.Plugin.JellyfinShare.dll` into it, readable by the Jellyfin user.
3. Restart Jellyfin. The log should show `Loaded plugin: Jellyfin Share 0.7.0.0`.
4. Configure the plugin as in step 3 above.

## Library ownership

In **Dashboard → Plugins → Jellyfin Share → Library ownership**, an administrator chooses for each movie and series library:

- **Owners**, the users who can share its items:
  - **Automatic** (the default): the only user who can open the library, if exactly one can. Users with access to all libraries do not count. Suits one personal library per user;
  - **A specific user**, chosen among the users who can open the library, including those with access to all libraries;
  - **Everyone who can open it**;
  - **Nobody**.
- **Receives shares**: whether shares can go into the library.
- **Receives shares from**: with receiving on, **Everyone** (the default) or only the users you tick. A removed or disabled user stays ticked until you untick them, and is ignored meanwhile. Ticking nobody receives from nobody.
- **Lends to borrowers** (jellyfin-share 2.3.0 or later; hidden with older sidecars): off by default. With it on, **Lends to** offers **Everyone** or only the users you tick, as for receiving.

A share goes into a library of the same kind that the recipient can open and that receives shares from the user who shares, the one the fewest users can open. Shares from different users can therefore land in different libraries of the same recipient. Everyone who can open that library sees the shared item. The page shows, for each library, whose shares land in it, and from whom when that is not everyone, for example *Bob (from Alice)*.

Users who can already open an item's library are not offered as recipients, and users with access to all libraries never receive shares.

The page also shows who can share from each library now, whose shares land in it, and any problem that keeps a setting from applying, for example a chosen owner who lost access. While you change settings, these lines show the result after saving, in italics, before anything is saved (jellyfin-share 2.1.0 or later; with older sidecars, save to see the effect). Such a library has no owners until the problem is fixed: it never falls back to a broader setting. Shares already made stay in place when ownership changes.

The sidecar stores the settings, by Jellyfin ID, so renaming users or libraries changes nothing; the plugin keeps no copy. Changes apply at once. If another administrator saved in the meantime, the page says so and reloads the settings, to be checked and saved again.

## Borrowing

A library that lends lets users who cannot open it browse its movies or series and **borrow** items into a library of their own that receives shares, without asking an owner. A borrow is the same link as a share, so it is listed in the owners' share dialog with a *Borrowed* badge, and an owner can remove it there. The borrower can return it from the catalog or from the item page, and can also return items shared with them.

Only enabled users who cannot already open the library, do not have access to all libraries, and can open a receiving library of the same kind can borrow. The settings page lists them for each library under *Can borrow*.

Borrowers see every title in a lending library, including items nobody shared with them. Turn lending on only for libraries whose contents you are happy to show to those users.

In Jellyfin Web, a **Borrow** button appears on the home page and the movie and show views when a library is lent to the user. Posters in the catalog load from Jellyfin's image endpoint, which serves images without authentication (verified on 12.4).

## Deletion protection

With symlinks (`LINK_MODE=symlink`, or `auto` across filesystems), a shared item in the recipient's library is a link into the owner's folder. If Jellyfin can write to media and a user may delete media, deleting such an item in Jellyfin would delete the owner's files through the link: for an episode or a season, Jellyfin deletes the files themselves, not the link.

The plugin prevents that. It refuses, with `403 shared_item_protected`, every Jellyfin request that deletes the files of an item reached through a symlink share: deleting items (one or several), images, subtitles, and lyrics. It applies to every user, administrators included. The recipient sees an error and nothing is deleted; the owner can still unshare the item. Other actions on shared items, such as favorites or played state, are not affected.

- **Recommended setup**: media read-only for Jellyfin. Deleting a shared item then fails in Jellyfin anyway, with symlinks and hardlinks alike, and the plugin's check is an extra safeguard.
- **Hardlinks**: deleting a shared item removes only the recipient's copy; the owner's files are not touched, so the plugin allows it. The sidecar still lists the share until the owner unshares it.
- **Writable media and symlinks**: deletions are blocked, but Jellyfin can still write into the owner's folders through the links, for example NFO files, artwork, trickplay images, or downloaded subtitles saved next to media. Turn those options off in every library, or mount media read-only.

The plugin recognizes a symlink share by the `.jellyfin-share` file the sidecar keeps in every library folder that receives shares: a symlink directly in such a folder is a share. Both rules are part of the plugin API's filesystem conventions, which change only with a new major version. It only reads file attributes for this check and never writes to media. Deletions that do not go through Jellyfin's API, such as another plugin deleting items on its own, are not covered.

## Web client

With **Load the sharing client in Jellyfin Web** enabled (the default), the plugin adds `<script defer src="../JellyfinShare/client.js"></script>` to Jellyfin Web's `index.html` as it is served. The path is relative to `/web/`, so a Jellyfin base URL is kept. Files on disk are not changed, so Jellyfin updates are not affected, and turning the setting off restores the original page. Users must reload Jellyfin Web after a change.

`GET /JellyfinShare/client.js` is public, like the rest of Jellyfin Web, because the page loads it before sign-in. The plugin fetches it from the sidecar's `/jellyfin-share/client.js` over the internal network on each request, so the sidecar keeps the only copy and updating the sidecar updates the client. If the sidecar is unreachable, the route answers 502 and the log says why.

No reverse proxy is involved: Jellyfin can be reached directly, and the sidecar only needs to be reachable from Jellyfin. The client calls only the plugin's endpoints.

If you loaded the client another way before, with JavaScript Injector or a patched `index.html`, remove that method and the reverse proxy for `/jellyfin-share/*`. A second copy of the client is harmless, since the client ignores it.

The plugin works alongside other plugins that modify `index.html`, such as File Transformation and JavaScript Injector.

## User and library changes

The sidecar re-reads users and libraries from Jellyfin every 5 minutes. The plugin also tells it to re-read them right away (`POST /plugin/v1/refresh`) when a user is created, deleted, or updated, which includes changes to library access, and when a library is added, removed, renamed, or has its folders or options changed. Changes in a burst are combined into one request, sent 3 seconds after the last change and at most 30 seconds after the first.

Sidecars without this route keep working with the 5-minute re-read; the plugin logs this once and tries again after an hour. Failures are logged as warnings and never affect Jellyfin.

## Sidecar token

The plugin authenticates the Jellyfin user and passes the verified user ID to the sidecar, which trusts it because the request carries a shared token. Generate one, for example with `openssl rand -hex 32`, and set the same value as `PLUGIN_TOKEN` on the sidecar and as **Plugin token** in the plugin settings. Anyone with the token can act as any user towards the sidecar and change library settings: keep the sidecar on the internal network and do not publish its port.

## Endpoints

Item and borrowing endpoints require a signed-in Jellyfin user (API keys are rejected with `user_required`). Library and status endpoints require a Jellyfin administrator. IDs are Jellyfin GUIDs.

| Route | Purpose |
|---|---|
| `GET /JellyfinShare/Items/{itemId}` | Share state of an item the user owns |
| `PUT /JellyfinShare/Items/{itemId}/Shares/{recipientId}` | Share the item with a user |
| `DELETE /JellyfinShare/Items/{itemId}/Shares/{recipientId}` | Remove the share |
| `GET /JellyfinShare/Catalog` | Libraries lent to the user |
| `GET /JellyfinShare/Catalog/{libraryId}` | One page of a lent library's movies or series. Query: `search`, `startIndex`, `limit` (others are not forwarded) |
| `PUT /JellyfinShare/Borrows/{itemId}` | Borrow an item from a lent library |
| `DELETE /JellyfinShare/Borrows/{itemId}` | Return it, identified by the item in the lending library |
| `GET /JellyfinShare/Received/{itemId}` | Whether an item in the user's libraries was borrowed or shared with them (`404 not_received` otherwise) |
| `DELETE /JellyfinShare/Received/{itemId}` | Return it, identified by the user's copy |
| `GET /JellyfinShare/Libraries` | Library ownership settings, with owners, receivers and problems. Administrators only |
| `PUT /JellyfinShare/Libraries` | Replace the library ownership settings. JSON body, as the plugin API describes. Administrators only |
| `POST /JellyfinShare/Libraries/Preview` | The libraries as the given settings would leave them, without saving. Same body as `PUT`, without a revision check. Administrators only |
| `GET /JellyfinShare/Status` | Connection check, administrators only |
| `GET /JellyfinShare/client.js` | The Web client, forwarded from the sidecar. Public |

Item, borrowing and library endpoints forward to the sidecar's [plugin API](https://github.com/T0ls/jellyfin-share/blob/master/docs/plugin-api.md) and return its responses and error codes unchanged. Errors raised by the plugin itself use the same `{"code", "message"}` body:

| HTTP | `code` | Meaning |
|---|---|---|
| 403 | `user_required` | The request was not made as a Jellyfin user |
| 503 | `plugin_not_configured` | The sidecar URL or token is missing or invalid, or the sidecar rejected the token |
| 502 | `sidecar_unavailable` | The sidecar cannot be reached or did not answer with JSON |
| 504 | `sidecar_timeout` | The sidecar did not answer in time (15 seconds for reads, 120 for changes, including borrowing and returning). A change may still complete |
| 400, 413 | `invalid_request` | `PUT /JellyfinShare/Libraries` and `POST /JellyfinShare/Libraries/Preview` only: the body is not UTF-8 or exceeds 1 MB. Other malformed bodies get the sidecar's `400 invalid_request` |

Jellyfin's own endpoints that delete media files answer `403 shared_item_protected` for items shared through a symlink (see [Deletion protection](#deletion-protection)).

A sidecar older than 2.0.0 answers the library endpoints with `404 not_found`; the settings page then asks to update it. A sidecar older than 2.1.0 answers previews with `404 not_found`; the page then asks to save to see the effect. A sidecar older than 2.3.0 answers the borrowing endpoints with `404 not_found`, which the Web client takes as "no borrowing".

The details of plugin-side failures are in the Jellyfin log, prefixed with `Jellyfin Share:`.

## Release

1. Set the new version in `build.yaml` (`version`, `changelog`) and in the project file (`AssemblyVersion`, `FileVersion`), and update the install paths above. Change `targetAbi` and the Jellyfin package versions together when targeting a new Jellyfin version.
2. Commit, then push a tag `v<version>`, for example `v0.4.0.0`.

The Release workflow builds and tests the plugin, then publishes a GitHub release with `jellyfin-share_<version>.zip` and `manifest.json`. The manifest's `imageUrl` (in `build.yaml`) points to `images/jellyfin-share.png` on master (16:9, 1280×720). The manifest keeps every earlier version from the previous release's manifest, so Jellyfin servers on older versions still find a compatible one. `scripts/package.py` checks that the tag matches the versions in `build.yaml` and the project file.

## Compatibility

Jellyfin plugins are built against one server ABI. `Jellyfin.Controller` in the project file and `targetAbi` in `build.yaml` must match the Jellyfin version you target. Rebuild when Jellyfin changes ABI.

## License

[MIT](LICENSE)
