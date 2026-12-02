# 2nd|Seat design notes

## The two brains

| | Map brain | Vision brain |
|---|---|---|
| Job | Warn ahead of time | Make the final call |
| Source | Player's own game files + telemetry position | Game window capture |
| Sees | Curves, ramps, lane layout, speed limits 500 m+ ahead | Cars, brake lights, cut-ins, traffic lights, wrecks, police |
| Can't see | Traffic, anything that moves | Far ahead, around corners |
| Output | Path (lane centre + planned offset), comfort speed | Lane offset, lead car, hazards, confidence |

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

1. **Input test** (now): plugin + console `T` test. Confirm the `steering`, `aforward`, `abackward` mix names in a fresh `controls.sii`, the steering direction, and whether the game's `input_*` telemetry includes our device.
2. **Shared core:** move HaulDeck's game-file reader (`SectorReader`, `FullMapBuilder`) and `PhoneServer` into a common library both apps use.
3. **Map brain v1:** highways only. Road lanes from road looks, find the truck's lane, path + comfort speed. Lane assist on highways.
4. **Phone page:** engage/STOP, set speed, status and "why".
5. **Vision v1:** Windows.Graphics.Capture + ONNX Runtime (DirectML). Train our own small model on recorded drives. Start with lead car + brake lights.
6. **Full mode** on highways (speed + gap).
7. Junctions (prefabs), traffic lights, GPS route following.

## Performance

Measure early how much a small vision model costs on the game PC. If it's too much, options are a smaller model, lower capture resolution / rate (e.g. 20–30 fps), or only running the expensive detectors when the map says something is coming.

## Ports

| Port | What |
|---|---|
| 47811 | Game plugin ↔ app (localhost only) |
| 47815 | Phone page (home network, pairing code) |

HaulDeck uses 47801 / 47805, so the two apps can run side by side.
