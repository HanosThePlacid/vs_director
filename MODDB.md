# VS Director Fork 1.5.10

**VS Director Fork** is a community fork of [VS Director](https://mods.vintagestory.at/vsdirector) by HansJack (VSCN-Studio). Record your gameplay as a replay, then fly a camera through it, set up shots and export a video. All core features (replay recording, camera paths, timeline, follow cameras, video export) are the original author's work. This fork adds server-wide recording, voice capture, smart camera presets, and much smaller and faster replays.

> Alpha: expect bugs. Please report fork bugs on this page's issue tracker, not to the original author.

---

## What's new in 1.5.10

### Ricochet battles look like the real thing
Ricochet draws most of its effects itself, so earlier versions could not record them. Now recorded and replayed:
- Gun and artillery **smoke**, explosions, flares, muzzle light, casings, bullet holes and shells in flight.
- **Collapsing buildings**: pieces fall, break apart and throw bits, just as they did.
- Gun recoil and spin-up, reloads, satchel charges, fire light, and engine, track and horn sounds.
- Vehicle doors, lights, cranes, cargo and lean, plus railway track and train cars.
- Fixed: floating tires, and field guns flickering in and out.

**Old recordings** get their smoke and explosions rebuilt from the recorded sounds and sparks. Collapses, casings, recoil, reloads and engine sounds were never saved, so they need a new recording. Effects only your own screen shows (HUD, hit markers, camera shake) are not recorded, and server-side recordings do not contain these effects yet.

### Cameras stay out of the terrain
- Follow, over-shoulder and orbit cameras look ahead and go around walls and hills. **On by default for newly added elements**, because cameras kept ending up inside blocks. Untick "Keep camera out of terrain" on the element to turn it off. Elements you saved earlier keep their choice.
- Hand-placed camera paths show the parts that go through terrain in **red**. **Fix clipping** in the row menu moves the path out; undo brings it back. Your paths are never changed on their own.
- Tracking cameras can watch the **Closest player**. Tripod cameras only turn, they never move.
- The auto director no longer films dead, downed or absent players.
- Adding a keyframe no longer throws the free camera back to the first keyframe.
- **Ctrl+R** is now also redo while a replay is open in the editor.

### Export
- **Player names** in exported videos. **On by default**, so videos now show names; untick "Player names" in the export window for the old look.
- The export window remembers your settings, even if you did not export. "Export once with this preset" no longer overwrites them.
- 100 % now means finished. Mixing the sound is part of the progress.
- Fixed: voices still in the video after hiding every voice row, in recordings saved in parts.

### Time, weather and players
- Replays show the **date, season and time of day** of the recording. Only your own view changes, not the world or server.
- Fixed: the viewing world's mist could hide the whole replay.
- Fixed: two bodies after a death with the Dead mod.
- Fixed: players or vehicles missing in recordings saved in parts.
- New in Settings > Interface: **Revived players glow (cyan)**. On as in the normal game; turn it off to hide the glow on your screen.

### Loading and fixes
- Jumping back to the start of a replay no longer reloads terrain that never changed.
- Fixed: some replay blocks could stay behind after closing a replay.
- Fixed: a gun sound could loop forever after stopping a replay.
- Experimental support for the VSPT path tracing mod (missing interface, double player model). Please report how it works for you.

## What's new in 1.5.9

### Every option now explains itself
Settings, the replay panel, the View tab, the export window and the Creation editor show a small **(?)** next to options. Hover it to read what the option does and when to use it.

### Replays you record
- **Long recordings are one entry.** Recordings are saved in parts every **15 minutes** by default (so a crash loses at most one part), but the parts show and play as one recording in the list. Change it in Settings > Replay.
- **If saving fails you are told.** A "Replay NOT saved" window appears with **Retry save**; the recording stays in memory until it is saved.
- New default name: `Replay yyyy-MM-dd-HH:mm:ss`.
- Replay folders per world now have readable names (server name + date). Old folders are renamed automatically on the next join.

### Players in replays look right
- Fixed: players leaning sideways, lying on the ground or tilted while running (a stuck death animation and Ricochet gun model effects were played back).
- Fixed: some remote players invisible (spectator check on the live player, or the Dead mod hiding a player who was recorded while dead).
- Fixed: players stuck lying down (Downed mod) after they got back up.
- Fixed: far players flashing in and out during "follow the action".
- New in View > World: show or hide **Survival**, **Creative** and **Spectator** players separately.

### Cameras and presets
- First-person follow with **show hands**: hands and held item now turn with the head. Off by default; the "Follow: first-person POV" preset turns it on.
- Smart presets ask how long to run: preset default, 30 s, 1/2/5/10 min, **To the end** or **Whole recording**. Change it later from the preset group's menu.
- Presets that need a player use the player you last focused.
- Player picker in keyframes has a search box.
- Voice rows are folded into one row by default (button still unfolds them).

### Surface only
- Tall builds and towers are no longer cut off.
- Fixed holes in canyon and river walls (sky showing through).

### Export and fixes
- Editing overlays (entity boxes, look lines, camera path, composition guides) are hidden in exported videos.
- Fixed a crash with the async particles option while a replay plays.
- Fixed "{0} blocks" errors filling the log.
- The hidden gun camera tuning settings are now built in.

## What's new in 1.5.8

### Heads up: "Surface only" is now on by default
When you watch a replay, only the **ground surface** is loaded now: for every 32x32 area, the chunk holding the surface plus the chunk above it (so trees are not cut off). Everything deeper, like caves, mines and rock under the ground, is **not loaded and not shown**. If your replay happens underground, or you want to fly the camera through caves, turn it off: replay panel > Replay range > **Surface only (strict test)**, or Settings > Replay.

**Why:** a 45 minute replay of a big base can hold 7000+ chunks, and most of them are rock nobody ever sees. Skipping them means the game no longer receives, unpacks and builds meshes for all that rock (the server skips sending them too when it runs the mod). Together with the changes below, jumping back and forth in a long replay went from about half a minute to a few seconds.

### Replays load much faster
- Terrain loads ring by ring outward from the recording player, with the direction they are heading first. No more far chunks before the ones you are looking at.
- Only the ground surface is rebuilt by default; buried rock is skipped until the camera goes underground. **Surface only** mode also keeps one chunk above the surface so tree tops are not cut off.
- Seeking restores chunks in parallel. A 37 minute jump takes about 13 seconds.
- Farmland data is skipped (it was most of a big base's block data). Blocks are still restored.
- Honest loading bar: shows chunks near the camera and changed blocks left.
- Replays start with the camera behind the recording player.
- 4 chunks around every recorded player are always loaded.

### Recording
- Up to 512 creatures, players and vehicles recorded at once (was 256). Vehicles (e.g. Ricochet trucks and tanks) are kept before creatures.
- Long sessions can be split every N minutes.
- Replays that visited another dimension (PvP arena, minidimension) show their terrain and actors again.

### Offscreen camera (OBS)
- The offscreen camera hears from its own position, or from the player's (new **Audio at player** setting). With the mod on the server, sounds near the camera are sent to you even when you are far away.
- Fixed: music faded out when you walked away from the camera.
- Fixed: voices came out of the wrong ear.
- Fixed: your own sounds attached to the player (e.g. Ricochet gunshots and reloads) were missing.

### Timeline
- Option to fold all players' voice rows into one.
- Follow element start and end keys can be dragged apart when they overlap; clicks hit the right track with voices folded.
- Pausing a replay freezes foliage, water, fog and particles.
- Ghost player nametags.

### Fixes
- Crash when hovering crops on replay terrain built on your client (watching another server's replay).
- Fixed timeline sliders and keyframe dragging.

## What's new in 1.5.7

### Smart presets: a director that knows the future
Smart presets read the replay first and then plan the shots, so the camera is already in place when something happens. All of them now follow the same directing rules: start a little before the moment, hold a little after, no flip-flopping between shots, stay on one side of the action, slow motion only on the payoff.

**New activity presets**
- **Smart: tree felling**: steady side and shoulder shots while you chop, a wide shot when the tree comes down.
- **Smart: mining**: follows you through the tunnel, with a darker cave look underground.
- **Smart: hunting**: stalks with the hunter, follows the chase, over-the-shoulder on the kill, then a slow orbit of the catch.
- **Smart: cave dive**: follows you in, rides your own path through the tunnels, switches to your point of view, and picks you up again as you come out.
- **Smart: cave cross-section**: films the dive from *inside* the rock. The hill is cut open in front of the camera, so you see the cave and the player from the side, like a cutaway drawing.
- **Smart: journey montage** and **Smart: farming**.

**New social presets** (best with friends)
- **Smart: group arrival**: pulls out wide when three or more players meet up.
- **Smart: reaction**: cuts to the nearest listener for a moment when someone laughs or shouts (voice chat).
- **Smart: duel**: two players fighting: a two-shot from one side, over the shoulder on hits, slow motion on the final blow.

**New mood packs**: Cozy homestead, Grim aftermath, Nature documentary (grade, time of day and weather in one click).

### Cameras that don't get stuck in terrain
- Every preset camera keeps rock, tree trunks, leaves, tall grass and bushes out of the view. When something blocks the shot, the camera smoothly raises, turns a little or comes closer, then holds that spot, so it doesn't jitter.
- **Trail camera** (new follow option): the camera rides along the player's own path a few blocks behind. The player walked through every spot on that path, so the camera never ends up inside rock. Great for caves.
- **First person: show hands** (new follow option): first-person view where you see your arms, tools and weapons, like in normal play.
- **Cutaway** (new follow option): don't draw anything between the camera and the player, so you can film through walls and hills.

### Much faster seeking
- Jumping around the timeline only redoes the blocks that changed, nearby terrain first, the rest while it plays. Big server recordings went from 5 to 12 seconds per jump to almost instant.
- Settings → Replay → **"Jumping on the timeline"**: Fast (default), Near only, or Full (old behaviour). You can also set how much terrain is rebuilt first, and use a smaller area when the camera is underground.
- Video exports always rebuild everything, so videos are complete.

### Lighting and weather
- Held lanterns and torches light up in replays again, for every recorded player.
- Weather (rain, snow, lightning) is recorded and plays back live, and torch smoke and fire particles come from the replay terrain, which makes replays smaller.

### For servers
- **Player access** (`/directoraccess off|safe [distance]`): decide what ordinary players may do with VS Director. In safe mode the camera can't go into blocks or far from the player.
- **Anti-peeking:** without the "see underground" permission, replays only show terrain the player could see, and the free camera can't enter solid ground. No more cave and base spotting through replays.
- **Live spectate:** `.director spectate <player> [first|third]`, with `next`, `prev` and `inventory` (shows their hotbar and backpack read-only). Spectator game mode gets the camera tools on servers running VS Director.

### Other
- Smaller replay files: block entities and terrain are stored in shared pages. `.director replay upgrade` converts old replays in the background and keeps the originals.
- Director settings and dialogs free the mouse and close with Esc.
- OBS offscreen recording: game sounds outside their range are muted, and the game window no longer flickers while it records.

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
- **150+ camera presets** (follow cams plus 30+ smart presets like auto director, kill cam, death replay, conversation, trailer, tree felling, hunting, cave dive) with a searchable preset browser (favourites, recent, most used).
- Video export through **OBS** (Ctrl+F9 or `.director obs start`) or FFmpeg MP4.
- **Voice capture** in replays: Aegis Voice, RP Voice Chat, YHPVC (your voice and other players', placed on the speaker).
- Fade grade, slow-motion time effect, "ends shot/element" keyframes.
- **Cross-world replays:** watch a replay recorded in one world while in another world or on another server.

---

## Install
- **Client:** drop the zip into your Mods folder. VSImGui is built in, so no separate download is needed.
- **Server (optional):** install it on the server only if you want server-wide recording. Players without the mod can still join.
- Built for Vintage Story **1.22.x** (tested on 1.22.7). A **1.21.6 / 1.21.7** build of 1.5.10 is in the files list as **1.5.10-rc.1**.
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
- **Smart presets** need something to find: "build timelapse" needs blocks to have changed, "mob chase" needs a chase, "discovery cuts" needs a first copper, tin or trader, "hunting" needs a kill, "cave dive" needs a trip underground. They start from the playhead, so move it to just before the moment.
- **Seeking slow?** Settings → Replay → "Jumping on the timeline" should be on **Fast**.
- **Camera inside a cave wall?** Use a follow camera with **Trail camera** ticked, or the "Smart: cave dive" preset.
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
