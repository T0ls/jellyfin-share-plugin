# jellyfin-share-plugin

Jellyfin plugin for [jellyfin-share](https://github.com/T0ls/jellyfin-share). The plugin integrates sharing into Jellyfin. The sidecar remains the only component with write access to media and performs the filesystem operations, so Jellyfin can keep its media mounts read-only.

**Status: early setup.** The plugin currently provides:

- a **Sidecar URL** setting in **Dashboard → Plugins → Jellyfin Share**;
- a **Test connection** button, backed by `GET /JellyfinShare/Status` (administrators only), which calls the sidecar's `/health` endpoint.

Planned:

- serving the sharing endpoints from Jellyfin itself, which removes the reverse proxy;
- injecting the Web client without a manual loader script;
- reacting to Jellyfin library events instead of polling.

## Requirements

- Jellyfin 12.4 or later
- A running jellyfin-share sidecar reachable from the Jellyfin server

## Build

The build needs the .NET 10 SDK. Without a local SDK, use the official container:

```sh
docker run --rm -v "$PWD":/src:z -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet build -c Release
```

The plugin is `Jellyfin.Plugin.JellyfinShare/bin/Release/net10.0/Jellyfin.Plugin.JellyfinShare.dll`.

## Install manually

1. Create `plugins/JellyfinShare_0.1.0.0/` in the Jellyfin configuration directory, `/config` in the official Docker image.
2. Copy `Jellyfin.Plugin.JellyfinShare.dll` into it, readable by the Jellyfin user.
3. Restart Jellyfin. The log should show `Loaded plugin: Jellyfin Share 0.1.0.0`.
4. In **Dashboard → Plugins → Jellyfin Share**, set the sidecar URL, for example `http://jellyfin-share:8000`, save, and select **Test connection**.

Third-party plugins run with the full privileges of the Jellyfin server.

## Compatibility

Jellyfin plugins are built against one server ABI. `Jellyfin.Controller` in the project file and `targetAbi` in `build.yaml` must match the Jellyfin version you target. Rebuild when Jellyfin changes ABI.

## License

[MIT](LICENSE)
