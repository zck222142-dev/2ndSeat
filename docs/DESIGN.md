# 2nd|Seat design notes

## The two brains

| | Map brain | Vision brain |
|---|---|---|
| Job | Warn ahead of time | Make the final call |
| Source | Player's own game files + telemetry position | Game window capture |
| Sees | Curves, ramps, lane layout, speed limits 500 m+ ahead | Cars, brake lights, cut-ins, traffic lights, wrecks, police |
| Can't see | Traffic, anything that moves | Far ahead, around corners |
| Output | Path (lane centre + planned offset), comfort speed | Lane offset, lead car, hazards, confidence |

## Roles (changed in v0.4)

Vision is primary: it finds the lane and the truck steers along what it sees. The map is an
advisor: comfortable speed for curves, a small lean to the outside before big curves, and
junction warnings. If the map doesn't know the road it simply gives no hints; it never stops
2nd|Seat by itself.

## Vision v1

- Windows.Graphics.Capture of the game window (borderless / windowed), at the scan rate set in
  the app (10–60 per second).
- Calibration: 4 clicks on your own lane's lines (near-left, near-right, far-left, far-right),
  taken centred in the lane. Works with any camera view.
- Top-down warp (our own homography) to 180×240, lane = 60 px wide in the middle.
- Stripe filter: brighter than the road on both sides, divided by local brightness (works in
  shade and with headlights). Threshold = max(15, mean + 2·std).
- Sliding windows (12) per line, least-squares curve, smoothing with the last picture.
- Confidence from how much of each line was seen, lane width, and jumps. Below 55%: hand back.
  In full drive, lower confidence = slower (down to 70%).

## Arbiter rules (in order)

1. **The player always wins.** Brake pressed = hand back.
2. **Stale or unsure = hand back.** Truck state > 100 ms old, vision > 150 ms old or low confidence.
3. **Map plans, vision restricts.** Vision can only lower speed / add gap / brake, never go faster than the map allows.
4. **Lane position: vision wins on the fine detail.** If map and vision disagree by more than ~1.2 m, hand back.
5. **Never re-engage by itself.** After a hand-back the player turns it on again.

## Safety in the plugin itself

The game plugin doesn't trust the app blindly:

- 200 ms watchdog: no `drive` message → all controls zero.
- Values clamped; steering rate limited (can't yank the wheel).
- Paused / menus → all controls zero, must re-engage.
- Driving bridge is localhost only.

## Roadmap

1. ✅ **Input test**: plugin + console `T` test. Confirm the `steering`, `aforward`, `abackward` mix names in a fresh `controls.sii`, the steering direction, and whether the game's `input_*` telemetry includes our device.
2. ✅ **Shared core:** move HaulDeck's game-file reader (`SectorReader`, `FullMapBuilder`) and `PhoneServer` into a common library both apps use.
3. 🔧 **Map brain v1** (in testing): highways only. Road lanes from road looks, find the truck's lane, path + comfort speed. Lane assist on highways.
4. **Phone page:** engage/STOP, set speed, status and "why".
5. **Vision v1:** Windows.Graphics.Capture + ONNX Runtime (DirectML). Train our own small model on recorded drives. Start with lead car + brake lights.
6. **Full mode** on highways (speed + gap).
7. Junctions (prefabs), traffic lights, GPS route following.

## Map brain v1: how it works

- **Build map** runs HaulCore's builder with `withRoadNet`: SCS's own `scs_packer` unpacks each archive, sectors give roads (with their start/end nodes) and junction ids, `def/world` gives road looks (lane counts, `road_offset`, lane width).
- The look's position inside a road item isn't assumed: each of the first 6 values after the header is matched against the road look names, and the best match is used. Build notes in the app show how well that worked.
- Lane geometry: right-hand lanes go start → end, left-hand lanes go end → start; lane *i* centre = `road_offset / 2 + (i + 0.5) × lane width` from the centre line. **To verify in game** with the mini map and "Position" readout.
- Junctions: driven straight through only when another node of the junction lies straight ahead and points the same way (a Hermite curve between them). Otherwise "junction ahead: take over".
- Comfortable speed: curvature every 10 m, `v = √(1.6 m/s² × radius)`, slowing at 1 m/s².

## Performance

Measure early how much a small vision model costs on the game PC. If it's too much, options are a smaller model, lower capture resolution / rate (e.g. 20–30 fps), or only running the expensive detectors when the map says something is coming.

## Ports

| Port | What |
|---|---|
| 47811 | Game plugin ↔ app (localhost only) |
| 47815 | Phone page (home network, pairing code) |

HaulDeck uses 47801 / 47805, so the two apps can run side by side.
