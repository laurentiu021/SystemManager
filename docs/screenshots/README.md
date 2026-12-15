# Screenshots

This folder holds the screenshots referenced from the main
[README.md](../../README.md). If you're here to add new ones, follow the
conventions below so they render cleanly in the README.

## File naming

`<tab>.png`, where `<tab>` is the tab's sidebar label lowercased with every run of
non-alphanumeric characters turned into a single hyphen. No number. So "Standby List
Cleaner" is `standby-list-cleaner.png`, "Privacy & Telemetry" is
`privacy-telemetry.png`, "Camera/Mic/Location" is `camera-mic-location.png`, and
"Profile Export / Import" is `profile-export-import.png`.

These files used to carry a zero-padded number for the tab's position on the left rail,
and that number re-broke on every insertion: adding one tab shifts every tab below it
without touching a single filename, so 23 of the 43 files were numbered for a different
tab than the one they showed, one of them by eight places (#1664). A name has no such
failure mode — adding a tab now touches nothing that already exists.

The trade is that renaming a tab renames its screenshot, and
`ArchitectureTests.EveryScreenshotSlug_NamesARealTab` fails until you do. That is
deliberate rather than tolerated: a renamed tab almost always means the header inside
the image now says the old name too, so the file needs recapturing and not just moving.
The guard tells you which files, by name.

## What is here

The shots in this folder are the dark theme, one per tab. Two subfolders hold the rest:

- `light/` — thirteen of the same tabs in the light theme, named the same way.
- `appearance/` — the Appearance panel open over the Dashboard, `dark.png` and `light.png`.

50 of the 60 tabs have a shot. The 10 without one are Bandwidth Monitor,
Camera/Mic/Location, DNS & Hosts, Environment Variables, Notification Blocker,
Process Manager, Recent Changes, Services, Startup Manager and Task Scheduler.
None of them is missing because the tab is unfinished. Each one is a page of the capturing
PC's own data: its services, startup entries, scheduled tasks, running processes, the apps
that used its camera or microphone, its per-app network traffic, its DNS servers and hosts
file, the apps that send it notifications, its change history and its environment values.
Blurring that would leave a shot of nothing, so these tabs are left out on purpose. Do not
add one without reading Privacy check below.

Those two counts are held against the source by
`ArchitectureTests.TheScreenshotInventory_MatchesWhatIsOnDisk`, which counts only the
files at the top of this folder, so the light-theme and Appearance shots do not change it.

The animated tour lives under [`docs/gifs/`](../gifs/). `feature-tour.gif` is at the top of
the README: the Dashboard through every dark and light theme preset, then a pass over the
main tabs in each theme. `feature-tour.mp4` is the same tour at full resolution, linked
from the README.

The whole set, GIF and video included, was captured on v1.137.54. A tab whose layout
changes after that needs its shot retaken in the same pull request that changes it, or the
README shows a page the app no longer has.

## Format and size

- **Format**: PNG, lossless. No JPEG (banding in the dark theme looks bad).
- **Size**: 1920 × 1044, the app window alone with no OS taskbar. Keep every new shot the
  same size as the set so the gallery lines up.
- **File size**: aim for each shot under 300 KB. 12 of the current 65 are larger,
  up to about 620 KB, because they are full pages of text; a lossy pass would blur the text
  the shot exists to show.
- **Tour**: the GIF is 1280 wide for the README; the MP4 keeps the full 1920 × 1044.

## Capturing

On a PC you use for testing:

1. Start SysManager and size its window to 1920 × 1044.
2. Navigate to each tab in order, let it populate, and take a shot with
   the Windows **Snipping Tool** (`Win+Shift+S`) using the **Window** mode.
3. Save each here under the name the File naming section above derives from that tab's
   sidebar label. A light-theme shot goes in `light/` under the same name.
4. For tabs with live data (Dashboard, Resource History, Ping), wait a few seconds
   so the charts have data to display.
5. Run the Privacy check below on every shot before it is committed.

## Privacy check before commit

A shot taken on a real PC shows that PC. Nothing in a committed shot may identify the
machine or the person, let anyone track it, or tie the app to the PC it was captured on.
Installed app names may show; nothing else that belongs to the PC may.

Blur, in every shot, GIF frame and video frame:

- The CPU and GPU model names, and the names of temperature sensors.
- Drives: letters, labels, sizes, models and serial numbers. On the Dashboard that is the
  whole Storage card.
- User and machine names, file and folder paths, and links to anything on the PC.
- IP addresses, host and server names, DNS servers and network adapter names.
- Audio and display device names, and the power plan's name.
- Any GUID, hash, serial, timestamp or chart time axis that is specific to the PC.

Blur by averaging the region into a single row of colour and stretching it back, then
softening the edges. A plain Gaussian blur over text can be partly reversed; an averaged
row cannot. Then look at every shot again, at full size, before committing it.

These may stay visible, because they are the same on many PCs or are public already:
generic quantities (amount and speed of RAM, number of threads, screen resolution), the
Windows edition and build, uptime, toggle states, standard Windows and Store app IDs,
the `laurentiu021` handle, links to this repository and a release's SHA256.

## Linking from README

The README's **Screenshots** section groups the shots as the sidebar does, one `<details>` block
per group, with each image linked to its full-size file and its `alt` set to the tab's exact
sidebar label:

```html
<a href="docs/screenshots/disk-analyzer.png"><img src="docs/screenshots/disk-analyzer.png" width="280" alt="Disk Analyzer"></a>
```

`ArchitectureTests.EveryScreenshotSlug_NamesARealTab` checks that alt text as well as the file
name. The light-theme shots have a group of their own after the sidebar groups.

Once you've added new shots, update [README.md](../../README.md) to
reference them (see the Screenshots section for the current layout).
