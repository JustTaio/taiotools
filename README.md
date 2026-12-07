# taiotools

Dalamud plugins for Final Fantasy XIV.

| Plugin | What it does |
| --- | --- |
| [Mount Scaler](#mount-scaler) | Mounts grow and shrink with their riders' height. |
| [Mount Taxi](#mount-taxi) | Teleport, mount up and fly to your map flag in one go. |
| [Liner Honorific](#liner-honorific) | Your Honorific title shows the song you're playing in Liner. |
| [Timeline Theater](#timeline-theater) | Watch the videos from your X timeline in game. |
| [Natural Pose](#natural-pose) | Pose in GPose by dragging hands and feet, within real joint limits. |

## Install

1. In game, type `/xlsettings` and open the **Experimental** tab.
2. Under **Custom Plugin Repositories**, paste this URL, click **+**, tick **Enabled**, then **Save and Close**:
   ```
   https://raw.githubusercontent.com/JustTaio/taiotools/main/repo.json
   ```
3. Type `/xlplugins` and install the ones you want.

## Mount Scaler

The game sizes each mount once, when it's summoned, for the rider's race and gender at an average height. If someone is taller or shorter (height slider, Penumbra racial scaling, Customize+ / Brio), or changes race or gender with Glamourer, their mount stays the same size. Mount Scaler sizes the mount for how its driver actually looks.

- Works on your mount and on other players' mounts (can be turned off). Others are scaled by the mods you see on them, e.g. through Lightless or Mare sync.
- Everyone sitting on a scaled mount, passengers included, stays their normal size.
- Client-side and visual only: only you see it, and hitboxes and nameplates are unchanged.
- Turning the plugin off or dismounting puts everything back to normal.

`/mountscale` opens the settings:

- **Strength**: 0% leaves mounts vanilla, 100% follows your height change fully.
- **Keep rider at normal size**: you're attached to the mount and would otherwise grow and shrink with it.
- **Scale other players' mounts** (on by default).
- **Move camera with mount height** (off by default): aims the camera higher or lower as your seat moves with the mount's size. Zoom is left alone.
- **Include Customize+ / Brio scale**: also follow extra model scale from those plugins.

## Mount Taxi

Gets you to your map flag in one go. It teleports to the aetheryte closest to the flag, hops the aethernet in cities, mounts up and travels there. Needs **Lifestream** and **vnavmesh**.

Place a flag, then type `/taxi`, click **Taxi to flag** beside the open map, or click **Taxi** in the server info bar. `/taxi stop` cancels a ride and `/taxi config` opens the settings.

- If you're already in the flag's zone and closer to it than any aetheryte, it skips the teleport.
- It walks if the flag is close (30 yalms by default) or the zone doesn't allow mounts.
- It flies where you have flying unlocked and rides on the ground everywhere else, then lands and dismounts at the flag.
- A ride stops when you cancel it, enter combat, clear the flag, the teleport fails, or the path gets stuck after one retry.

It won't start in duties, PvP, housing interiors, combat, or while crafting or gathering. Flags in residential wards aren't supported yet.

Settings: start automatically when a flag is placed, which mount to use (a specific one, Mount Roulette, or a random 2-seater or 4-seater), wait for passengers, walking distance, dismount on arrival, and quiet mode.

## Liner Honorific

Sets your [Honorific](https://github.com/Caraxi/Honorific) title to the song you're playing in [Liner](https://tryliner.fun), and puts your normal title back when the music stops. Friends on a sync plugin that supports Honorific see it too.

**Linux only.** FFXIV runs under Wine, which can't see Linux's MPRIS media interface, so a small helper reads Liner over MPRIS and writes `~/.local/state/liner-nowplaying.json` for the plugin. Install it once (needs `playerctl` and `jq`):

```bash
./install-liner-helper.sh
```

`/linertitle` toggles it and `/linertitle config` opens the settings.

The template fills in `{title}`, `{artist}` and `{album}`. Text in `[brackets]` disappears when a placeholder in it is empty, and artist parts are dropped first when the title is over Honorific's 32-character limit. Example: `♪ {title}[ - {artist}]`.

The glow can be off, a solid colour, or one of Honorific's supporter gradients. Gradients only show while Honorific's "enable supporter only features" box is ticked; support Caraxi on [Ko-fi](https://ko-fi.com/Caraxi) if you use them.

## Timeline Theater

Plays the videos and GIFs from your X **Following** or **For You** timeline, or from an X search, in an in-game window. It has seek, next/previous, loop and auto-advance controls. `/xvideo` opens the player and `/xvideo settings` opens the settings.

- **Login**: it reads your x.com login straight from Firefox and keeps it in memory only. You can paste the `auth_token` and `ct0` cookies instead; pasted cookies are saved in plain text in the plugin's config.
- **Read-only**: it only fetches timelines, searches and your account name. It never likes, posts or follows.
- **Max videos per account** keeps one busy account (or one heavy retweeter) from filling the list.
- It uses x.com's unofficial internal web API, the same one the website uses. That's against X's terms and can break whenever X changes its site. If fetching stops working, try **Re-discover** under Advanced settings.

## Natural Pose

A posing tool for GPose. With **Realistic limits** on, every joint stays within a human range: elbows and knees only bend one way, heads can't spin round, and spines, wrists and fingers stop where a real body would. `/npose` opens the window, and it opens by itself when you enter GPose.

- **Drag handles**: drag the purple dot on a hand, foot, the hips or the head and the body follows. A hand reaches with the arm first, then the shoulder and spine join in. Dragging the hips crouches or leans the body with the feet planted. Hold **Alt** while dragging to move toward or away from the camera.
- **Elbows and knees**: drag them to swing the joint around the limb while the hand or foot stays put.
- **Pins**: right-click a hand or foot to pin it (gold ring). Pinned limbs stay where they are while you pose the rest. Feet start pinned.
- **Hand shapes**: select a hand or finger and pick Relaxed, Grip, Fist, Point, Pinch, Spread or Flat, with a strength slider and a both-hands option.
- **Rotate gizmo**: click any bone to fine-tune it. Undo, redo, reset bone and reset pose are in the toolbar.
- **Mirror left/right**: whatever you do to one arm, leg, hand or foot happens to the other side too, relative to the body, so the spine, neck, head and hips stay free. In mirror mode a hand drag only bends the spine forwards or backwards, so both hands land on matching spots. **Copy left to right** and **Copy right to left** make an existing pose symmetrical in one click.
- **Save and load poses**: **Save pose** writes what you see (body, face and hair) as a Brio `.pose` file, and **Load pose** / **Load body only** read any Brio `.pose` file. The file picker starts in Brio's pose library folder, so poses move freely between the two plugins. Like Brio's default, loads set joint turns only, so a pose from another race or height fits your body; tick **Include hips position** for sitting or kneeling poses. Loaded poses keep their exact look; **Fit to limits** pulls every joint back within its limit.
- **Posing in the world with LivePose**: with Simple Heels' LivePose turned on (`/heels livepose`), open `/npose` outside GPose to pose yourself with the same handles and limits. Each finished drag, gizmo turn or hand shape is added to your LivePose pose for the emote you're doing, so LivePose saves it and synced friends see it. Undo, redo and reset work on that LivePose pose. Posing pauses in combat.

Don't pose the same actor in Brio at the same time; the two will fight over the bones.

## Building

```bash
./build.sh                  # build all of them
./build.sh MountTaxi        # or just one
./release.sh MountTaxi      # build, update repo.json, put the zip in dist/
gh release create MountTaxi-v0.1.0 dist/MountTaxi.zip
```

Builds need the .NET 10 SDK.
