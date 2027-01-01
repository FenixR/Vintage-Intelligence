# Client-Server Config Sync & Networking

Follow these contracts whenever a mod stores settings, syncs server state, or exchanges custom packets between client and server.

## Config Split & Authoritative Sync

| Concern | Contract |
| :--- | :--- |
| **Mod config files** | Use `api.LoadModConfig<T>(filename)` / `api.StoreModConfig<T>(cfg, filename)` for per-mod JSON config. |
| **Synced world config** | Use `api.World.Config` for world-scoped toggles read by JSON patch `condition` rules or both sides. |
| **Authoritative push** | Load config on `StartServerSide(ICoreServerAPI)`. Subscribe to `sapi.Event.PlayerNowPlaying` and push a DTO to the joining player via `IServerNetworkChannel.SendPacket(dto, player)`. |
| **No client trust** | Re-validate client-initiated requests on the server (permissions, range, inventory contents, claim protection, cooldowns). |

## Channel Registration Symmetry

- Call `api.Network.RegisterChannel("<modid>")` and `.RegisterMessageType<T>()` inside shared `Start(ICoreAPI)` — **in the exact same order on both sides**.
- `protobuf-net` / VS channel message indices depend on registration order. Registering a message only inside `StartClientSide` or `StartServerSide` shifts indices and crashes or drops packets in multiplayer.
- Bind handlers (`SetMessageHandler`) separately in `StartServerSide` / `StartClientSide`.

## `[ProtoContract]` DTO Rules

- Mark every network packet class with `[ProtoContract]` and every serialized field/property with a stable `[ProtoMember(n)]` (1-based, never reuse deleted tag numbers).
- Provide a parameterless constructor (explicit or implicit).
- **Zero client types (`BR-05`):** DTOs shared by both sides MUST NOT declare `Vintagestory.API.Client`, `Cairo`, or `OpenTK` fields or properties. Send primitive IDs, asset code strings, floats, ints, or byte arrays instead.

## Persistent State vs One-Shot Packets

- **Persistent entity / block-entity state:** Store in `WatchedAttributes` / `TreeAttribute` so VS persists it across save/quit/reload and syncs it to joining clients. Call `MarkPathDirty("<key>")` after mutating nested trees or `ItemStack`s.
- **One-shot notifications / config snapshots:** Use Protobuf packets over `INetworkChannel`.
- **Save-quit-reload verification:** Whenever writing persistent `BlockEntity` or entity attributes, test setting state, stopping cleanly (soft exit), restarting the same `worldName` in `vs_debug_session`, and verifying every attribute survives reload.

## `modinfo.json` Side Flags

- Match `requiredOnClient` and `requiredOnServer` to your network contract:
  - `"side": "Universal"` + custom `INetworkChannel` → set both `"requiredOnClient": true` and `"requiredOnServer": true`.
  - Pure server-only utility with zero custom packets or synced blocks/items → `"requiredOnClient": false`.
- Keep `modid` lowercase alphanumeric (`^[a-z][a-z0-9]*$`) and keep channel names unique to avoid colliding with other mods.
