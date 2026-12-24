# Jellyfin Plugin - Jellyfin Share

Share movies and series between users' libraries in Jellyfin, straight from Jellyfin Web.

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

Each user keeps their own library. Open a movie or series you own, select **Manage sharing**, and share it with another user: it appears in their library and plays in any Jellyfin app. Administrators can also let a library lend, so other users borrow titles from it themselves.

The plugin is one half of [jellyfin-share](https://github.com/T0ls/jellyfin-share). It adds sharing to Jellyfin Web and checks who is signed in; the jellyfin-share container does the filesystem work, so Jellyfin can keep its media read-only.

**New here?** Follow the [Quick start](https://github.com/T0ls/jellyfin-share#quick-start) in the jellyfin-share README. It sets up the container and this plugin together.

## Features

- **Manage sharing** on movie and series pages: share or unshare with a user in one click.
- **Borrowing**: browse libraries lent to you and borrow titles into your own library, then return them.
- **Library settings** in the Dashboard: owners and viewers of each library, who receives shares from whom, and who can borrow.
- **Personal settings** for every user: hide the buttons, and as an owner choose receiving and lending of your libraries.
- **Deletion protection**: deleting a shared item in Jellyfin never deletes the owner's files, even with writable media.
- **Nothing else to install**: no reverse proxy, no loader script, no other plugin. The client loads through Jellyfin itself, and changes to users and libraries are picked up right away.

## Requirements

- Jellyfin 12.4 or later
- A running jellyfin-share sidecar reachable from the Jellyfin server, version 3.0.0 or later (plugin API v2). Personal settings and owner editing need 3.1.0, removing the shares of deleted users needs 3.3.0, keeping borrowed copies needs 3.4.0, and borrowing from links needs 3.5.0. With older sidecars, the connection test and the settings page ask to update it; for those, use plugin 0.7.0.0

## Install

1. In **Dashboard → Plugins → Repositories**, add a repository with the URL `https://github.com/T0ls/jellyfin-share-plugin/releases/latest/download/manifest.json`.
2. In **Dashboard → Plugins → Catalog**, install **Jellyfin Share**, then restart Jellyfin.
3. In **Dashboard → Jellyfin Share** (in the sidebar, under Plugins), set the sidecar URL, for example `http://jellyfin-share:8000`, and the plugin token (see [Sidecar token](#sidecar-token)), save, and select **Test connection**.

Updates appear in the catalog like those of other plugins. Third-party plugins run with the full privileges of the Jellyfin server.

### Install manually

1. Create `plugins/JellyfinShare_0.12.0.0/` in the Jellyfin configuration directory, `/config` in the official Docker image.
2. Copy `Jellyfin.Plugin.JellyfinShare.dll` into it, readable by the Jellyfin user.
3. Restart Jellyfin. The log should show `Loaded plugin: Jellyfin Share 0.12.0.0`.
4. Configure the plugin as in step 3 above.

## Libraries

In **Dashboard → Jellyfin Share → Libraries**, an administrator configures each movie and series library:

- **Owners**: tick them among the users who can open the library, including users with access to all libraries. Owners share the library's items with other users and receive shares and borrows into it. Everyone else who can open the library is a **viewer**: they see everything in it, including what its owners received or borrowed, and change nothing. No owner ticked is allowed: the library is then configured but nobody shares from it or receives into it.
- **Receives shares**: whether shares go into the library.
- **Receives shares from**: with receiving on, **Everyone** (the default) or only the users you tick. Users who own no library of the same kind are shown disabled, since they have nothing to share that would land here. A removed or disabled user stays ticked until you untick them, and is ignored meanwhile. Ticking nobody receives from nobody.
- **Lends to borrowers**: off by default. With it on, **Lends to** offers **Everyone** or only the users you tick. Users who cannot borrow from this library are shown disabled, with the reason: they can already open it, have access to all libraries, or own no library of this kind that receives.
- **Allow keeping** (jellyfin-share 3.4.0): shown while lending is on, off by default. Borrowers can keep a copy of what they borrow from this library: the sidecar copies the files into their library, so the copy stays after the original is deleted and takes disk space there.
- **Only through links (not in the catalog)** (jellyfin-share 3.5.0): shown while lending is on, off by default. The library stays out of the catalog, but borrowers can still borrow an item from a direct link to it, such as **Play on Jellyfin** in Jellyseerr.

**Not configured.** A new library starts not configured: nobody shares from it, it receives nothing, and it lends nothing. The page marks it and offers **Configure this library**, which proposes the only user who can open it as owner, if there is exactly one. **Set as not configured** turns a library back.

A share goes into a library of the same kind that the recipient **owns** and that receives shares from the user who shares, the one the fewest users can open. Shares from different users can therefore land in different libraries of the same recipient. Everyone who can open that library sees the shared item. Users with access to all libraries never receive or borrow, and users who can already open an item's library are not offered as recipients.

For each library, the page shows its owners, its viewers, whose shares land in it (and from whom, when that is not everyone, for example *Bob (from Alice)*), who can borrow from it, and any problem that keeps a setting from applying, for example an owner who lost access. While you change settings, these lines show the result after saving, in italics, before anything is saved. An owner who cannot apply is ignored; the other owners still count. Settings never move files: shares already made stay in place, and the current owners manage them.

**Owner editing** (jellyfin-share 3.1.0; hidden with 3.0.0): with **Owners can change receiving and lending of their libraries** on (the default), owners change *Receives shares*, *Receives shares from*, *Lends to borrowers* and *Lends to* of the libraries they own from their own settings. Only administrators choose owners. Turn it off to keep these settings for administrators only.

The sidecar stores the settings, by Jellyfin ID, so renaming users changes nothing; the plugin keeps no copy. Jellyfin gives a renamed library a new ID: jellyfin-share 3.3.0 recognizes it by its folders and keeps its settings. Saving sends every configured library. Changes apply at once. If another administrator saved in the meantime, the page says so and reloads the settings, to be checked and saved again.

When upgrading from jellyfin-share 2.x, the sidecar converts the old settings once: an automatic or specific owner becomes that owner, *Everyone who can open it* becomes everyone who could open the library at that moment, *Nobody* becomes a library without owners, and an automatic setting with zero or several users becomes not configured. Check the page after upgrading.

## Borrowing

A library that lends lets users who cannot open it browse its movies or series and **borrow** items into a library they own that receives shares, without asking an owner. A borrow is the same link as a share, so it is listed in the owners' share dialog with a *Borrowed* badge, and an owner can remove it there. The borrower can return it from the catalog or from the item page, and can also return items shared with them.

Only enabled users who cannot already open the library, do not have access to all libraries, and own a receiving library of the same kind can borrow. The settings page lists them for each library under *Can borrow*.

Borrowers see every title in a lending library, including items nobody shared with them. Turn lending on only for libraries whose contents you are happy to show to those users.

In Jellyfin Web, a **Borrow** button appears on the home page and the movie and show views when a library is lent to the user. Posters in the catalog load from Jellyfin's image endpoint, which serves images without authentication (verified on 12.4).

## Personal settings

With jellyfin-share 3.1.0, every user finds **Jellyfin Share** in their own settings (user menu → Settings), after Controls. It opens a dialog where they can:

- hide the **Share** and **Borrow** buttons in Jellyfin Web. Nothing else changes: they still receive shares and are still offered as recipients;
- as owners, change receiving and lending of their libraries, with the same summary as the administrator's page, unless an administrator turned owner editing off. Then the libraries are shown read-only.

The dialog is part of the Web client served by the sidecar; the plugin forwards its requests.

## Deletion protection

With symlinks (`LINK_MODE=symlink`, or `auto` across filesystems), a shared item in the recipient's library is a link into the owner's folder. If Jellyfin can write to media and a user may delete media, deleting such an item in Jellyfin would delete the owner's files through the link: for an episode or a season, Jellyfin deletes the files themselves, not the link.

The plugin prevents that. It refuses, with `403 shared_item_protected`, every Jellyfin request that deletes the files of an item reached through a symlink share: deleting items (one or several), images, subtitles, and lyrics. It applies to every user, administrators included. The recipient sees an error and nothing is deleted; the owner can still unshare the item. Other actions on shared items, such as favorites or played state, are not affected.

- **Recommended setup**: media read-only for Jellyfin. Deleting a shared item then fails in Jellyfin anyway, with symlinks and hardlinks alike, and the plugin's check is an extra safeguard.
- **Hardlinks**: deleting a shared item removes only the recipient's copy; the owner's files are not touched, so the plugin allows it. The sidecar still lists the share until the owner unshares it.
- **Writable media and symlinks**: deletions are blocked, but Jellyfin can still write into the owner's folders through the links, for example NFO files, artwork, trickplay images, or downloaded subtitles saved next to media. Turn those options off in every library, or mount media read-only.

The plugin recognizes a symlink share by the `.jellyfin-share` file the sidecar keeps in every library folder that receives shares: a symlink directly in such a folder is a share. Both rules are part of the plugin API's filesystem conventions, which change only with a new major version. It only reads file attributes for this check and never writes to media. Deletions that do not go through Jellyfin's API, such as another plugin deleting items on its own, are not covered.

## Web client

Since jellyfin-share 2.0.0 the plugin is the only way to use it: the sidecar's session-token API under `/jellyfin-share/api/` and the reverse proxy in front of Jellyfin are gone.

With **Load the sharing client in Jellyfin Web** enabled (the default), the plugin adds `<script defer src="../JellyfinShare/client.js"></script>` to Jellyfin Web's `index.html` as it is served. The path is relative to `/web/`, so a Jellyfin base URL is kept. Files on disk are not changed, so Jellyfin updates are not affected, and turning the setting off restores the original page. Users must reload Jellyfin Web after a change.

`GET /JellyfinShare/client.js` is public, like the rest of Jellyfin Web, because the page loads it before sign-in. The plugin fetches it from the sidecar's `/jellyfin-share/client.js` over the internal network on each request, so the sidecar keeps the only copy and updating the sidecar updates the client. If the sidecar is unreachable, the route answers 502 and the log says why.

No reverse proxy is involved: Jellyfin can be reached directly, and the sidecar only needs to be reachable from Jellyfin. The client calls only the plugin's endpoints.

If you loaded the client another way before, with JavaScript Injector or a patched `index.html`, remove that method and the reverse proxy for `/jellyfin-share/*`. A second copy of the client is harmless, since the client ignores it.

The plugin works alongside other plugins that modify `index.html`, such as File Transformation and JavaScript Injector.

## User and library changes

The sidecar re-reads users and libraries from Jellyfin every 5 minutes. The plugin also tells it to re-read them right away (`POST /plugin/v2/refresh`) when a user is created, deleted, or updated, which includes changes to library access, and when a library is added, removed, renamed, or has its folders or options changed. Changes in a burst are combined into one request, sent 3 seconds after the last change and at most 30 seconds after the first.

When a user is deleted, the plugin also tells the sidecar at once (`POST /plugin/v2/users/{id}/deleted`, jellyfin-share 3.3.0). The sidecar checks that the user is gone, removes the shares and borrows they received that nobody else sees, and keeps the others, shown as *Deleted user*.

Sidecars without this route keep working with the 5-minute re-read; the plugin logs this once and tries again after an hour. Failures are logged as warnings and never affect Jellyfin.

## Sidecar token

The plugin authenticates the Jellyfin user and passes the verified user ID to the sidecar, which trusts it because the request carries a shared token. Generate one, for example with `openssl rand -hex 32`, and set the same value as `PLUGIN_TOKEN` on the sidecar and as **Plugin token** in the plugin settings. Anyone with the token can act as any user towards the sidecar and change library settings: keep the sidecar on the internal network and do not publish its port.

## Endpoints

Item, borrowing and personal settings endpoints require a signed-in Jellyfin user (API keys are rejected with `user_required`). Library and status endpoints require a Jellyfin administrator. IDs are Jellyfin GUIDs.

| Route | Purpose |
|---|---|
| `GET /JellyfinShare/Items/{itemId}` | Share state of an item the user owns |
| `PUT /JellyfinShare/Items/{itemId}/Shares/{recipientId}` | Share the item with a user |
| `DELETE /JellyfinShare/Items/{itemId}/Shares/{recipientId}` | Remove the share |
| `GET /JellyfinShare/Catalog` | Libraries lent to the user |
| `GET /JellyfinShare/Catalog/{libraryId}` | One page of a lent library's movies or series. Query: `search`, `startIndex`, `limit` (others are not forwarded) |
| `GET /JellyfinShare/Borrows/{itemId}` | Whether you can borrow an item reached by a direct link, with its name and state (jellyfin-share 3.5.0) |
| `PUT /JellyfinShare/Borrows/{itemId}` | Borrow an item from a lent library |
| `DELETE /JellyfinShare/Borrows/{itemId}` | Return it, identified by the item in the lending library |
| `PUT /JellyfinShare/Borrows/{itemId}/Keep` | Keep a borrowed item: copy its files into your library (jellyfin-share 3.4.0) |
| `GET /JellyfinShare/Received/{itemId}` | Whether an item in the user's libraries was borrowed or shared with them (`404 not_received` otherwise) |
| `DELETE /JellyfinShare/Received/{itemId}` | Return it, identified by the user's copy |
| `GET /JellyfinShare/Me` | The user's own settings: preferences and the libraries they own (jellyfin-share 3.1.0) |
| `PUT /JellyfinShare/Me/Libraries` | Change receiving and lending of libraries the user owns. JSON body, as the plugin API describes |
| `POST /JellyfinShare/Me/Libraries/Preview` | The user's settings as that change would leave them, without saving |
| `GET /JellyfinShare/Me/Preferences` | The user's preferences, such as `showControls` |
| `PUT /JellyfinShare/Me/Preferences` | Change them. JSON body |
| `GET /JellyfinShare/Libraries` | Library settings, with owners, receivers, senders, borrowers and problems. Administrators only |
| `PUT /JellyfinShare/Libraries` | Replace the library settings. JSON body, as the plugin API describes; a library left out becomes not configured. Administrators only |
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
| 400, 413 | `invalid_request` | Endpoints with a JSON body only: the body is not UTF-8 or exceeds 1 MB. Other malformed bodies get the sidecar's `400 invalid_request` |

Jellyfin's own endpoints that delete media files answer `403 shared_item_protected` for items shared through a symlink (see [Deletion protection](#deletion-protection)).

The plugin speaks plugin API v2. A sidecar older than 3.0.0 answers every endpoint with `404 not_found`; the connection test and the settings page then ask to update jellyfin-share, and the Web client hides sharing and borrowing. A sidecar that no longer serves v2 answers `410 api_version_unsupported`, passed through unchanged; the page then asks to update the plugin.

The details of plugin-side failures are in the Jellyfin log, prefixed with `Jellyfin Share:`.

## Development

### Build

The build needs the .NET 10 SDK. Without a local SDK, use the official container:

```sh
docker run --rm -v "$PWD":/src:z -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet build -c Release
```

The plugin is `Jellyfin.Plugin.JellyfinShare/bin/Release/net10.0/Jellyfin.Plugin.JellyfinShare.dll`.

### Test

Unit tests cover the sidecar client, the endpoints' error handling, the Web client injection, and refresh notifications. They run in CI:

```sh
docker run --rm -v "$PWD":/src:z -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet test -c Release
```

`tests/e2e/run.sh` runs the plugin against a real Jellyfin and sidecar in throwaway containers, without a reverse proxy: sharing and borrowing through the API, the injected Web client, refresh notifications on user and library changes, and, when Chrome or Chromium and Node.js are installed, the sharing and borrowing dialogs in headless Chrome (share and unshare, borrow from the catalog, return from the borrowed copy, and revoke a borrow). It needs Docker, Python 3, and a jellyfin-share checkout (`SIDECAR_DIR`, by default `../jellyfin-share`). It uses host port 18096 (`PORT`) and removes its containers at exit.

`tests/e2e/run-deletion.sh` runs Jellyfin with writable media and the sidecar from the jellyfin-share checkout, once with symlinks and once with hardlinks: deleting a symlink share or borrow in Jellyfin must be refused and leave the owner's files intact, while deleting a hardlink share only removes the recipient's copy.

`tests/e2e/run-libraries.sh` tests the library settings page in headless Chrome against `tests/e2e/fake_sidecar.py`, a stand-in that implements plugin API v2's library routes on fixed users and libraries: owners and viewers, libraries that are not configured, senders and borrowers with their reasons, previews, saves that conflict with another administrator's, and sidecars that are too old or too new. It also checks that the borrowing endpoints forward to the sidecar as the signed-in user. It needs Docker and Python 3, and Chrome or Chromium and Node.js for the page.

## Release

1. Set the new version in `build.yaml` (`version`, `changelog`) and in the project file (`AssemblyVersion`, `FileVersion`), and update the install paths above. Change `targetAbi` and the Jellyfin package versions together when targeting a new Jellyfin version.
2. Commit, then push a tag `v<version>`, for example `v0.4.0.0`.

The Release workflow builds and tests the plugin, then publishes a GitHub release with `jellyfin-share_<version>.zip` and `manifest.json`. The manifest's `imageUrl` (in `build.yaml`) points to `images/jellyfin-share.png` on master (16:9, 1280×720). The manifest keeps every earlier version from the previous release's manifest, so Jellyfin servers on older versions still find a compatible one. `scripts/package.py` checks that the tag matches the versions in `build.yaml` and the project file.

## Compatibility

Jellyfin plugins are built against one server ABI. `Jellyfin.Controller` in the project file and `targetAbi` in `build.yaml` must match the Jellyfin version you target. Rebuild when Jellyfin changes ABI.

## License

[MIT](LICENSE)
