# GorillaMod — Puck mod

In overtime, a 13th player — **a gorilla** — comes onto the ice. It charges a random player,
tackles them flying, sits down for 10 seconds, then picks another victim. If the overtime period
ends with the score still tied, a **gunshot** rings out and the gorilla fades away.

> Status: **Slice 1 + Slice 2 complete.** Slice 1 = the host-side gorilla; Slice 2 streams it to
> every client so everyone sees it (experimental — needs the mod installed on all clients).

## What works

- **Trigger** — the gorilla appears the moment the game enters overtime (`GameState.IsOvertime`).
  For testing, press **`G`** (host only) to spawn/despawn it on demand, no overtime required.
- **Charge & hit** — it skates at a random spawned player and, on contact, breaks their balance
  (`PlayerBody.OnSlip()`) and launches them with a Rigidbody impulse. This reuses the exact recipe
  the game's own body-check uses, so it's server-authoritative: every connected client sees the
  victim go flying.
- **Visible to everyone** — the host streams the gorilla's transform to all clients, which build the
  same model locally (Slice 2), so every player with the mod sees the gorilla, not just the host.
- **Rest** — after a hit it sits for 10 seconds, then charges someone new (it avoids hitting the
  same player twice in a row when there's a choice).
- **Exit** — when overtime ends:
  - still tied (clock expired) → **gunshot** + fade-out,
  - someone scored (sudden-death winner) → quiet fade-out.
- **Look** — an all-black ape built from primitives (hunched, knuckle-walking stance) wearing a
  printed gorilla-face "cardboard cut-out" mask on the front of its head.

## Important: who sees what

Puck physics are **server-authoritative**, and the plugin API (`IPuckPlugin`) exposes no way to
register a custom network prefab — so the gorilla can't be a normal networked object. Instead:

| | Host (server) | Remote clients |
|---|---|---|
| Players getting tackled / launched | ✅ | ✅ (synced bodies) |
| The gorilla model | ✅ | ✅ — if the client has the mod (rebuilt locally from the streamed transform) |

A client **without** the mod sees the victims fly but not the gorilla. The host is always
authoritative for the AI and hits; clients only render.

## How it works

- The **AI** (movement, target picking, hits) is gated on `NetworkManager.Singleton.IsServer` — only
  the host runs it. It listens to `Event_Everyone_OnGameStateChanged` (the same event the
  Final10Countdown mod uses) to detect overtime start/end, ties, and game-over.
- **Networking (Slice 2):** there is no network prefab a plugin can register, so instead of spawning a
  networked object the host streams the gorilla's position + rotation (~20 Hz) to every client via
  `CustomMessagingManager` named messages, plus a one-shot "leave" message carrying the tied flag.
  Each client builds the same local model on the first update and eases it toward the stream; on
  "leave" it plays the gunshot (so everyone hears it) and fades. The transform is written as raw
  floats with the `FastBufferWriter.ForPrimitives` selector — the same trick the game's own
  serialization uses to stay bindable on net4.8.
- The body is built at runtime from Unity primitives (`GameObject.CreatePrimitive` + capsule
  "bones" placed between endpoints) — a hunched, **all-black** knuckle-walker. Puck renders with
  **URP**, so each part gets a `Universal Render Pipeline/Lit` material (a default primitive material
  would render magenta, and an *unlit* one collapses into a flat black blob — Lit shading is what
  makes the shapes read). Materials stay opaque during play and flip to alpha-blended only for the
  fade-out. Primitive colliders are stripped — hits are scripted, not physical, so the gorilla never
  accidentally shoves a networked body.
- The **face** is a "cardboard cut-out": the printed gorilla photo (`gorilla_mask.png`, which already
  has a transparent background) on a flat, *unlit*, alpha-blended, double-sided quad on the front of
  the head. The PNG is decoded at runtime (`Texture2D.LoadImage`, invoked by reflection to dodge a
  net4.8 `ReadOnlySpan` overload snag) and the material honours the image's own alpha, so the card's
  edge is the gorilla's head outline.
- The gunshot is synthesized PCM (noise transient + low boom), played through an AudioSource routed
  to the **Master** mixer group (resolved by reflection from `AudioManager`), same path the
  countdown mod uses for its beeps.

## Build

```
dotnet build
```

Requires Puck installed at the path in `<PuckPath>` in [GorillaMod.csproj](GorillaMod.csproj)
(currently `D:\SteamLibrary\steamapps\common\Puck`). The build copies `GorillaMod.dll` **and
`gorilla_mask.png`** into `<PuckPath>\Plugins\GorillaMod\`, where the game loads it on launch (check
the **MODS** menu). The mask PNG must sit next to the DLL; without it the gorilla just has a plain
black head.

## Test

1. Build, then launch Puck. Confirm `[GorillaMod] Enabled` in `<PuckPath>\Logs\Puck.log`.
2. Host a **practice / local** game and spawn a player (so the gorilla has a target).
3. Press **`G`**: the gorilla appears, charges you, and launches you. It then sits ~10s and
   charges again. Press `G` again to dismiss it.
4. For the real trigger, play a game into overtime; let the OT clock expire tied to hear the
   gunshot and watch it fade.
5. To verify Slice 2, connect a **second client that also has the mod**: it should see the gorilla
   itself, not just the launched players. A client without the mod sees only the carnage.

## Tunables

Constants at the top of [GorillaBehaviour.cs](src/GorillaBehaviour.cs): `ChargeSpeed`, `HitRange`,
`RestSeconds`, `HitForce` / `HitLift` (how hard victims fly), `GorillaScale`, `FadeSeconds`, and the
`TestKey`. Model proportions live in `BuildGorillaModel`; the gunshot waveform in `BuildGunshotClip`.
The gorilla is dropped onto the ice with a downward raycast; `FootClearance` sets how high its root
sits above the surface (raise it if the feet clip through, lower it if it floats). The face mask is
placed/sized by `MaskCenterY` / `MaskCenterZ` / `MaskWidth` / `MaskHeight` / `MaskTiltX`.

## Roadmap

- **Slice 2 — done.** The gorilla is streamed to all clients via `CustomMessagingManager` (see
  *How it works*). We deliberately did **not** use a networked `Puck` carrier: an extra puck could
  trigger phantom goals in sudden-death OT and confuse one-puck game logic. Streaming a transform and
  rebuilding the model locally avoids spawning any networked object.
- Possible later polish: a Mod Hub settings panel (like Final10Countdown), a thud/grunt on impact,
  an entrance roar.

## Repo layout

- `src/` — `GorillaModPlugin.cs` (IPuckPlugin entry) and `GorillaBehaviour.cs` (all the logic)
- `gorilla_mask.png` — the printed gorilla-face image used for the mask (deployed next to the DLL)

For the game API I read the ILSpy decompilation of `Puck.dll` in the sibling `EOG_countdown/decompiled/`
project. The `.csproj` already has a `Compile Remove="decompiled\**"` guard, so if you drop a copy in
here it won't be compiled — but it isn't required to build.
