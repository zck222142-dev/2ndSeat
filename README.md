# 2nd|Seat (2S)

A driving assist for **American Truck Simulator** and **Euro Truck Simulator 2**: lane assist first, full autopilot later.

2nd|Seat has two "brains":

- **Map brain (plans ahead):** reads the road network from your own installed game files and knows what's coming: big curves, ramps, speed drops. It slows down early and picks a line in the lane.
- **Vision brain (makes the final call):** watches the game screen for cars ahead, brake lights, people changing lanes, traffic lights, wrecks and police. It can always make the plan *more careful*, never less.

If either brain is unsure, or anything falls behind, 2nd|Seat hands the truck back to you. Pressing the brake always takes over.

> **Status: early development.** The game plugin and the driving core are in place. The map and vision brains are still placeholders, so it doesn't drive yet.

## Heavy on purpose

Vision runs every frame on your GPU. **Run 2nd|Seat on its own, with the game and as little else as possible.** It checks at startup and warns you about high CPU load or heavy programs (browsers, recording software).

## How it fits together

```
 ATS / ETS2 ──(official SCS SDK)── secondseat.dll ──localhost── 2nd|Seat app ──Wi-Fi── phone page
                                    telemetry + steering/       map brain
                                    throttle/brake device       vision brain
                                    + safety watchdog           arbiter
```

- Built only on official, first-party pieces: the SCS SDK, .NET and Windows APIs.
- Driving commands never leave the PC. The phone page only sends engage / stop / settings.
- The plugin lets go of all controls by itself if the app stops sending commands for 200 ms.

## Sibling project

2nd|Seat is a separate app from [HaulDeck](https://github.com/zck222142-dev/HaulDeck) (stream deck control). They'll share a common core library for the game plugin patterns and map reading, but they don't depend on each other.

## Installing and updating

Download `2ndSeat.exe` from the latest [release](https://github.com/zck222142-dev/2ndSeat/releases) and run it. It finds ATS / ETS2 in Steam and installs its game plugin by itself. When a new release is out, the app shows an **Update now** button.

## Key binds

Everything has a key bind that works while the game is in front: lane assist on/off, full drive on/off, STOP, set speed +/-, following gap +/-. Change them in the app (click a bind, press your keys). Defaults use Ctrl + Alt so they don't steal the game's own keys; STOP defaults to Pause. A sound plays when 2nd|Seat takes over and when it hands back.

## Building

GitHub Actions builds everything on push (see `.github/workflows/build.yml`). To build locally on Windows:

1. Download the official SCS SDK and build the plugin:
   `cmake -S src/GamePlugin -B build/plugin -A x64 -DSCS_SDK_INCLUDE=<sdk>/include` then `cmake --build build/plugin --config Release`
2. Copy `secondseat.dll` into `src/SecondSeat.App/Embedded/` (the app then installs it into the game), or straight into the game's `bin/win_x64/plugins` folder.
3. `dotnet run --project src/SecondSeat.App`

## License

MIT
