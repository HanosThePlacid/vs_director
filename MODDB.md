# VS Director Fork 1.5.6

**VS Director Fork** is a community fork of [VS Director](https://mods.vintagestory.at/vsdirector) by HansJack (VSCN-Studio). Record your gameplay as a replay, then fly a camera through it, set up shots and export a video. All core features (replay recording, camera paths, timeline, follow cameras, video export) are the original author's work. This fork adds server-wide recording, voice capture, smart camera presets, and much smaller and faster replays.

> Alpha: expect bugs. Please report fork bugs on this page's issue tracker, not to the original author.

---

## What's new in 1.5.5

### Weapon camera shots (new "Weapon" preset category)
Cinematic shots built around the weapon in a player's hand. They work with spears, swords and modded weapons, including Ricochet guns.

- **Weapon: blade to face**: looks from the blade towards the face, with the face on one third of the frame and the weapon filling the other side.
- **Weapon: down the blade**: looks along the weapon towards the target.
- **Weapon: low hero**: low angle that makes the player look big.
- **Weapon: locked to blade** (FOV 40 / 90 / 115): the camera is fixed to the weapon itself and turns and rolls with it, so the weapon stays still on screen and the world swings around it.
- **Weapon: locked on top** (FOV 40 / 90 / 115): the same lock, but above the weapon. Guns are seen down their top like iron sights.
- Shots keep the horizon level, never go inside terrain and no longer hide the player.
- **Gun camera tuning:** Settings → Replay has sliders for each lens (FOV 40, 90, 115), for long guns and handguns separately: distance past the muzzle, distance to the side, height, tilt and left/right turn. The defaults are already tuned.

### Watch replays far away from where they were recorded
On servers that do not run VS Director, terrain used to be invisible when you watched a replay far from the place it was recorded, because the server only sends land near you. The recorded terrain is now built on your own computer, so you see it from anywhere, even thousands of blocks away. Nothing is sent to the server, and it is all removed when the replay stops.

- On by default: Settings → Replay → "Show recorded terrain far from you".
- Only what the replay recorded is shown (the area around the player and camera). Land outside that area stays empty.
- Replays start without the long "loading terrain" wait on these servers.

### Export file name
The export dialog has a **File name** field. The video and its folder use that name and never overwrite an older export ("name (2)"). Several shots get _01, _02 and so on.

### Fixes
- Downed and dead players (Downed / Dead mods, e.g. on Ricochet servers) now lie on the ground in replays instead of standing idle.

---

## What's new in 1.5

### Server-wide recording (staff tool)
Install the mod on the server and it can record **every player at once**, all the time. Staff can later cut out any moment and watch it like a normal replay.

- `/serverreplay on` / `off`: start or stop recording the whole server.
- **Cut a slice** from the server recordings window (`.director serverreplays`):
    - **One player:** follow a single player.
    - **Several players:** tick the players you want; their recordings are merged.
    - **Everyone:** every player, even in different dimensions or thousands of blocks apart.
- **Live slices:** "Last 5 / 15 / 30 min" buttons cut what just happened while the recording keeps running, so you can check what a player did without stopping anything.
- Records player head direction, armour and clothes, held items, attack and death animations (including modded weapons), mobs, sounds, particles, footsteps, the red damage tint and block changes.
- **RP Voice Chat** is recorded on the server too, so voices play in slices.
- **Retention:** old recordings are deleted after a number of days or once a size cap is reached (`/serverreplay keep <days|forever>`, `/serverreplay cap <GB>`, `/serverreplay prune`).
- **Player notice:** `/serverreplay notice` tells joining players that the server records gameplay.
- Only staff can open recordings or change settings.

### Smaller, faster replays
- Replays are about **60% smaller** than before (a 32-minute replay went from 155 MB to about 62 MB).
- Seeking through long replays is much faster; jumping to the end of a 6-minute replay and back takes seconds.
- Animals and dropped items are recorded 10 times a second (players stay at 30). Playback blends smoothly between samples, so it looks the same.
- **Butterflies are not recorded by default.** They are decoration only, but took a big share of every replay. Turn them back on in Settings → Replay → "Capture butterflies" (server: `/serverreplay butterflies on`).
- **Optional "Trim hidden terrain when saving"** (Settings → Replay, off by default): blocks nobody can see, buried inside solid ground, are saved as plain rock. Files get noticeably smaller. Blocks near anything you mined or built, chests and other block entities, and everything you can see are kept exactly. Downside: a free camera flying *inside* the ground sees plain rock.
- Server recordings store their block list compressed (about 800 KB down to about 100 KB each).
- Older replays still open.

### New camera presets
- **Follow: weapon tip:** the camera rides the tip of your spear, sword or (modded) gun and looks back along the weapon.
- **Smart: build timelapse:** finds where the most blocks changed and orbits it while time speeds up.
- **Smart: base orbit:** slow orbit around your base.
- **Smart: mob chase:** follows the action when something chases or attacks a player.
- **Smart: discovery cuts:** cuts the camera to a player for a few seconds when they find copper, tin or a trader for the first time.

### Auto highlights
Replays automatically get markers for each player's **first copper, first tin, first clay, first loose chest and first trader**. Jump straight to those moments from the timeline.

### Fixes in 1.5.x
- The weapon tip camera no longer drifts away and keeps the replay loading.
- Repeated attacks with modded weapons now animate every time in server slices (before, only the first attack played).
- Server slices downloaded from Linux servers now save correctly on Windows.
- Replays from other worlds show up again in the replay list (newer replays were missing).
- Player head direction, first-person view angle and the death animation are correct in server slices.

---

## Features
- Replay recording of you, other players, mobs, items, terrain, sounds and particles.
- Free camera, camera paths with keyframes, follow cameras, timeline with markers and slow motion.
- **140+ camera presets** (follow cams plus smart presets like auto director, kill cam, death replay, conversation, trailer) with a searchable preset browser (favourites, recent, most used).
- Video export through **OBS** (Ctrl+F9 or `.director obs start`) or FFmpeg MP4.
- **Voice capture** in replays: Aegis Voice, RP Voice Chat, YHPVC (your voice and other players', placed on the speaker).
- Fade grade, slow-motion time effect, "ends shot/element" keyframes.
- **Cross-world replays:** watch a replay recorded in one world while in another world or on another server.

---

## Install
- **Client:** drop the zip into your Mods folder. VSImGui is built in, so no separate download is needed.
- **Server (optional):** install it on the server only if you want server-wide recording. Players without the mod can still join.
- Built for Vintage Story **1.22.x** (tested on 1.22.7).
- **Do not install together with the original VS Director.** If both are loaded, the fork disables itself. Both share the same VSDirector data folders, so switching keeps your replays and projects.

---

## Quick start guide

### 1. Record your first replay
1. Open the director panel with its hotkey (see **Settings → Controls**, search "VS Director") or type `.director panel`.
2. Start a replay recording with the hotkey, or `.director replay record`.
3. Play normally. Stop with the hotkey or `.director replay stop`.
4. The replay appears in the panel's replay list. Click it to watch.

### 2. Make a shot
1. While watching, pick a preset in the **preset browser** (try "Follow: chase cam", "Follow: first-person POV" or "Smart: auto director").
2. Or move the free camera where you want it and add **keyframes** on the timeline; the camera flies between them.
3. Use markers to jump around, and speed keys for slow motion.

### 3. Weapon shots
1. Pick a player holding a weapon or gun.
2. In the preset browser, open the **Weapon** category and pick a shot (start with "Weapon: locked to blade, FOV 90").
3. For guns, fine-tune the camera in **Settings → Replay → gun camera** if a weapon sits too close or too far.

### 4. Export a video
- **OBS:** have OBS running with WebSocket enabled, then press **Ctrl+F9** or type `.director obs start`. The fork starts and stops OBS recording for you.
- **MP4:** use the export button in the replay workspace (needs FFmpeg).

### 5. Server recordings (staff)
1. Install the mod on the server and restart it.
2. `/serverreplay on`
3. Later, type `.director serverreplays` in game.
4. Choose **One player**, **Several** or **Everyone**, set the time range (or press **Last 5 min**), then press **Watch** or **Save**.
5. Saved slices appear in your replay list under "Server recordings".

---

## Tips
- **Big replays?** Keep "Capture butterflies" off, and turn on "Trim hidden terrain when saving" unless you plan underground camera shots.
- **Voice not recorded?** Type `.director voice status`. For server recordings run `/serverreplay status`: it shows whether RP Voice Chat is hooked.
- **Terrain missing when you watch far away?** Make sure Settings → Replay → "Show recorded terrain far from you" is on. Record with a bigger snapshot radius to see more land around the action.
- **Watching a replay from another world or server:** it shows in the replay list with its world name. If blocks look wrong, run `.director dumpids` once in the world that recorded it.
- **Missing mods warning:** replays remember which mods were loaded. If you watch a replay without those mods, the panel tells you which ones are missing. If a replay switched your singleplayer mod set, `.director restoremods` puts your own mods back.
- **Smart presets** need something to find: "build timelapse" needs blocks to have changed, "mob chase" needs a chase, "discovery cuts" needs a first copper, tin or trader.
- Server staff can check storage use with `/serverreplay status` and `/serverreplay list`.

---

## Server commands (staff)

| Command | What it does |
|---|---|
| `/serverreplay on` / `off` | Start or stop recording every player |
| `/serverreplay status` | Recording state, voice hook, number of recordings, disk use, retention |
| `/serverreplay list` | List recordings |
| `/serverreplay keep <days>` / `forever` | Delete recordings older than this |
| `/serverreplay cap <GB>` | Total size limit (0 = none) |
| `/serverreplay prune` | Delete old recordings now |
| `/serverreplay notice` | Notice shown to joining players |
| `/serverreplay butterflies on` / `off` | Record butterflies (off by default) |

---

## Credits
- Original mod: **HansJack (VSCN-Studio)**, https://mods.vintagestory.at/vsdirector. Source: https://github.com/vscn-studio/vs_director (MIT License).
- Particle and animation editor parts adapted from InGameDevTools (Alodh, MIT).
- Fork: **ThePrayinKnight_** (MIT License). Source: https://github.com/HanosThePlacid/vs_director

Please report fork bugs here, not to the original author.
