# BIRD build: differences from upstream

This branch (`server-client`, **2.79.1.1008-BIRD**, code as at commit `efe60479`) compared with upstream master ([uewepuep/FPVTracksideCore](https://github.com/uewepuep/FPVTracksideCore), **2.79.1.955**, commit `3569a38f`), on 24 December 2026. The two split after upstream merged pull request #83 (lap editor, `838558e2`). Both are version 2.79.1. The build number counts commits since then, plus an offset (915 on both). Upstream's commits up to `3569a38f` are all here, except the ones listed under *Only in upstream*.

## Only in this version

**Timing**
- **racetimer gate timer**: two-receiver gates, through their timer API. It syncs to the gate's clock, catches up on missed detections after a reconnect, and has a *Count laps* setting: through the gate, seen by both receivers, or seen by either.
- **On/off switch for timers**: a timer can be switched off and keep its settings. It isn't connected or used, and its status icon shows a dimmed "Off". Right-click the icon to switch it on or off.
- **RSSI Analyser**: only connected timers' levels are shown, so a split timer that isn't connected no longer covers the primary's levels. Hidden on review PCs.
- **LapRF**: no errors before its first connect, and failed connects no longer log unobserved socket errors.
- **A timer that drops out during a race and comes back** is started again on its own. Every timer was, the ones that had stayed connected too, and could miss laps while it happened. If it can't be started it's tried again about once a second, its status icon shows a red "Restart", and "Timing system disconnected" is announced, with a message after the race. One failed attempt used to stop every timer for the rest of the race with nothing to show it.

**Multi-PC review**
- A second PC can review races (replays, laps, results) while the main PC runs the event. A race that's open on one PC is locked on the other, changes are picked up by the other PC, and nothing is saved over another PC's changes. The review PC can't change the schedule or start races.

**Races and results**
- **Sector times**: edit and disqualify sector times in the lap editor, and add or move them in the replay.
- **Pasted results**: a stage can use a range of positions from results pasted in, e.g. 17–32 of a 48-pilot result. Pilots who aren't in the event yet are counted on the table, and can be added when pasting or from its *Edit Settings*. That starts ticked in an event without any pilots.
- **Chase the Ace** counts wins, so it ends once someone has won twice.
- **Final Results** is a tab of its own (upstream combines all the result types in one Results tab). It can't be changed from a review PC.
- **Round generation**: a stage's next round is the stage's own, not a round of another type with the same number, and sheet stages no longer get stray races.
- **Bracket sheets**: saving, adding or removing a pilot part way through a bracket no longer sends the wrong pilots through. The list of who is who in the sheet was made again from first-round races that had already been flown and changed. A substitute put into a race takes the place of the pilot they replace for the rest of the bracket, and a swap is kept: both were undone by the next result if the pilot wasn't in the bracket, or if the bracket began after round 1. A pilot added to the event after the bracket was made gets an empty first-round place, if there is one, and nobody else moves.
- **False gate passes**: of two passes closer together than the minimum lap time, the one that makes the more likely lap is kept, judged from the pass before them. It was judged from the start of the race, which kept the wrong one in 135 of 310 test races with a false pass, and a pass already ruled out could be used to judge the next.
- **Stop** works while a race is waiting to start. Between "Arm your quads" and the tone it did nothing until the tone had sounded and the race had begun, and stopping during the announcement left the timing system running. The *Emergency Stop* announcement isn't cut off by "Race over".
- **A race that's running, or counting down to its start,** can't be deleted, cleared, reset or swapped for another until it's stopped, and neither can its round. Opening another race during the countdown started that one instead, and a race deleted while it was running stopped counting laps. The menu items are greyed out, with the ones in the main menu that delete or reload every race.
- **A race that can't be started**, e.g. when a timer doesn't respond, always says so, and its recording and the timing system are stopped. Depending on the kind of start it was started anyway, was left in its countdown, or nothing was said, and the recording carried on into the next race.
- **Laps added by hand afterwards** count where they belong. A race's result was timed from the last lap added, not the last one flown, so putting in a missed start or lap once the race was over gave the wrong time and number of laps. The places were right. The race time records and *remove last lap* went by the order they were added too.
- **The - on a round** asks before the round and its unflown races are deleted, and so does the - on a table of results. A round without races still goes straight away.
- **A results table's settings** (*Edit Settings* on a points or times table, e.g. rollover, drop worst round or which times it shows) are kept when the event's opened again, and so is a Pack Count table. The settings went back to what they were, and the Pack Count table was gone.
- **Points boxes** only have the keyboard while a number's being typed. After one had been clicked Space no longer started or stopped races, and Up and Down changed that pilot's points. A 5 typed into an empty box was taken for -5.
- **Changing the lap count** leaves races that have already been flown alone. It also changed the finished race that was still open, and its result.
- **A race stopped and resumed more than once** keeps the right time. Only the last pause was taken off the race clock, so a timed race ended early. Whether a pilot's last lap still counts, and whether they've finished, also goes by the race clock now; pauses were ignored.
- **The fastest lap** passes to the next fastest pilot when its race is reset or deleted, or its pilot is taken out of the race. It stayed the one to beat, and nobody was shown as the fastest until someone beat it. A record is only announced when it's been flown, not when records are worked out again.
- **The Live tab** follows changes made to the open race's pilots from the Rounds tab's right-click menu, or by a bracket sheet. It kept showing the pilots from before. During a race, pilots who have crashed out stay that way when another pilot's changed.
- **A pilot changed during a race**, from the menu or by dragging one on from the pilot list, gets the laps already flown on the channel, as the menu says. They were left with the pilot who had been taken out, and the new pilot's next lap was timed from the start of the race. Sector times go with the laps, after a race as well. No pass is missed as the pilot's changed, and a race can be saved at the moment a lap is added to it, which could fail.
- **"Arm your quads"** is said again on a new voice if the PC's sound fails as it's being said. If that fails too, the race still starts and there's a message after it. It started without a word, or, if there was no voice to be had, hung until *Stop* was pressed.
- The summary under a pilot's position shows their fastest lap when they haven't flown enough laps for a PB. It showed a time of 256204778 hours.

**Video and replay**
- Recordings cut short by a crash are repaired when their replay is opened. Everything that was recorded stays in the file. If part of it is damaged the replay ends there, but what comes after is kept.
- A capture device that drops out during a race and comes back, e.g. a knocked cable, no longer loses the recording so far. Once the device was back the recording was started again under the same file name, which deleted everything recorded before the dropout. It's now kept open and carries on in the same file, with a cut where the device was away. Laps either side of the cut still line up in the replay, and a lap from while the device was away goes to the cut. Where a recording can't carry on (the device comes back in another mode, or its own H.264 is being passed straight through), what there is so far is kept beside the new recording as `0.part1.mp4`, not deleted.
- A race's recording that was made in parts is put back into one after the race, so the replay shows all of it. That's after a race is resumed or recovered, a failed recording or a restarted graphics driver. The video isn't encoded again, and nothing is removed until what was added has been read back and compared. It stops for the next race to be recorded. If it's interrupted, by the app being closed too, it's finished the next time the event is opened. Parts that weren't recorded alike, e.g. at another resolution, are left as they are, with a message.
- *Video recordings to keep* set to 0 keeps every recording, and 0 is the default. Upstream's default is 50: once there are more recordings than that, counted over every event, the oldest are deleted when a race starts or an event is opened. Set to 0 there, all of them are deleted, the one being recorded included. A profile still on 50 is switched to 0 once, when it's next loaded. A number set after that is kept to, 50 too. Each recording deleted to keep to the number is named in the log, and a PC reviewing an event never deletes any.
- A recording that can't be written to is noticed within a second. The recording is finished, another is begun, and there's a message after the race. The first part is kept, and put back together with the rest after the race. After three failures in a row it gives up until the next race. It used to carry on with nothing being recorded, nothing to show it, and the app's memory filling up.
- Recording stops, and is finished off, when there's less than 500 MB left on the disk, so there's room to save the races. The time left to record in is shown on the video status icon when it's under an hour ("No Rec" when a recording has failed), with a message when an event is opened and after a race at 3 hours, 1 hour and 20 minutes.
- A race that's carried on with, by the *Resume* button or by being recovered after the app was closed or crashed, carries on being recorded. It wasn't recorded any further.
- A replay in a second window belongs to its own race. Laps added or changed in it went to the race open in the main window, or were lost if there wasn't one, and its pilots and lap lists changed when another race was opened or flown.
- A camera that sends H.264 no longer fills the PC's memory. Every decoded picture was kept, about 1 GB a second at 1080p60.
- Faster frame-by-frame stepping in replays.
- A replay stops on its last picture at the end, whether it's played there or the end of the seek bar is clicked. The old picture stayed up after a jump to the end, the clock ran on past the video, and one or more processor cores were kept busy until the replay was closed. A jump made just as the one before it was being started is no longer lost.
- Closing a replay can't lock up the app. It could when the replay was at its end. Closing one could also take a second or more, and leave its video thread running.
- Shortcuts to toggle fullscreen for a channel group's pilot, live or in replay. The hide-channel shortcuts work again.

**Interface, stability and builds**
- The auto runner shows the time left on its side button.
- The Photo Booth tab, and *Take photo* in the pilot list's menu, only show when a video source is assigned to the Photo Booth. The *Open Tab* menu lists only the tabs that are showing.
- The Lap Records, Lap Count, Points, Final Results, Channel List and Patreons tabs can each be switched off under *Tabs* in the application settings. It takes effect when the settings are saved, with no restart.
- A new event has its first round as soon as the Rounds tab is shown, however it's shown. It was only made by a click on the tab's button, so an event that opens straight on Rounds (the Patreons tab switched off) showed no round until another tab had been visited. The tab's keyboard shortcut left it empty the same way, as it does upstream.
- Opening an event doesn't load the theme again when nothing has changed. Upstream loads the theme in use from disk each time it's asked for, which is twice for every event opened (a third of a second here), so that a hand edit to a theme file shows after an in-app restart. Here it's loaded again only when a file in the theme's folder has changed, the profile asks for another theme, or the theme editor has been opened.
- An event with a lot of races opens several times faster. Races and results refer to their event, round, pilots and each other by ID, and loading converted each of those again for every reference: the whole event for every race and every result, a whole race for each of its results, and a search through every detection in the event for every lap. Each is now converted once in a load, detections are found through an index, and the race files are read several at a time. An event of 108 races and 3,600 laps that took 6.0 s to open takes 1.8 s, about what a small event takes. What's loaded is the same.
- Any event is on screen about half a second sooner after *Open* is clicked. It's shown at once, where it faded in over a third of a second. The round format spreadsheets are read in the background while the event loads: they were read on the window's thread before loading began, a quarter of a second in which the window didn't respond. The speech voice is set up as a loading step of its own once the event's layer has been added, so the window draws the event's first frame, its slowest, in the meantime.
- Text is drawn with Skia by default, which is 10-20 times faster than WPF, upstream's default on Windows. A profile from before is switched to Skia once, when it's next loaded. WPF can still be chosen: *Text Renderer* in the profile settings.
- Changing tab no longer stalls for a forced garbage collection (40-50 ms on every change). That's now done in the background, and only after a replay is closed. The stage label down the side of the Rounds tab is no longer rendered again on every frame.
- A drawing error no longer freezes the screen for 5 s or leaves images and rounds blank.
- Pilot photos drawn with a theme's mask no longer use up graphics memory for as long as they're on screen, about 200 MB a minute for each photo at 60 frames a second.
- When Windows resets the graphics driver, which froze the picture until the app was killed, the app finishes its recordings, starts itself again, opens the same event and resumes the race that was running, without asking. Laps finished in the few seconds between aren't timed. After three restarts in a row, each within 10 minutes of the last, it closes with a message instead. Windows with Direct3D only.
- Event files are written to a temporary file that then takes the place of the old one in a single step, so a power cut or a crash part way through a save can't damage one. A file that can't be read is copied to `<file>.unreadable-<date>` before it's saved over; it was taken as empty, and the next save wiped it. There's a message when a file can't be read or saved.
- Video Input Settings, Channel Settings and Keyboard Shortcuts can't be opened during a race: opening the video settings stopped the recording and cleared the race, even if they were cancelled. *Back to Event Selection*, and settings that reload the event, ask first during a race.
- Messages that come up during a race are held until it's over, as they'd take over the keyboard and mouse, the stop button included.
- Text and images removed by a click or a key press are disposed once the frame being drawn is finished with them. Clicks are handled on their own thread, and a texture disposed there while the frame still had it queued failed the frame or crashed the app outright (an access violation in Direct3D). It showed when adding a lap in the replay of a race with 200 laps, which rebuilds every lap marker on the seek bar.
- Video frame textures are disposed by the drawing thread, between frames. A video source cleaned up by the video thread disposed its texture there and then: when a capture device reconnects after dropping out, and whenever a replay is closed. The frame being drawn could still have that texture queued, or be copying a video frame into it, the same Direct3D failure as above. A picture whose source has dropped out is drawn blank until it's back, not from the disposed texture. A drawer disposed after its own frame failed (a channel's thumbnail) no longer waits 5 s for that frame to end, which stopped all drawing.
- The striped row backgrounds of the results tables (Lap Records, Lap Count, Points, Final Results) scroll with their rows. They stayed still while the rows scrolled over them.
- *Cancel* in an editor (pilots, points, event and sound settings, etc.) puts everything back. It kept what had just been typed if the box still had the keyboard, and if an item was changed, another looked at, and the first changed again, it only went back to the first change.
- *Choose* for a sound's file: cancelling the Windows dialog leaves the file as it was, where it took it away, so a beep was spoken as "BEEP". The file chosen is shown in the box, and isn't replaced by the old one on *Ok*. A sound whose file is missing goes back to its usual file and keeps its volume, words and other settings, which were all reset the next time an event was opened. So were those of a sound whose file box had been clicked in or emptied.
- Messages to an extension (*Notifier* set to *Extension Mode*) that are more than 3 s old aren't sent while nothing's answering. Each took 1.5 s to fail and the rest waited behind it, so an extension started during a race got them late: by up to 18 s on 19 December here, and 5 minutes on 20 November. One that's running but slow to answer still gets them all. It's logged once that nothing's answering, not for every message.
- Two things that never worked aren't offered: the four *Global / Unfocused* keyboard shortcuts, which nothing listens for, and the *7 man* and *8 man double elim 3 up* spreadsheet formats, which were listed with "0 pilots". Any other spreadsheet in the formats folder without an *FPVTrackside* tab is left out too.
- The loading screen can't be left up, blocking clicks, by a job that finished as it was being added.
- Loading the video devices can't hang the app when one of them can't be opened, and one failed job on the video worker thread no longer blocks or repeats the others.
- A profile whose event folder can't be reached (e.g. a review profile pointing at a share that's offline) no longer closes the app: the default profile is loaded instead, with a message saying why. Errors on the window's message loop are logged rather than lost.
- Stability fixes from event logs:
  - the RotorHazard status error storm is fixed;
  - speech recovers after audio device errors;
  - the web server stays up when its port is taken;
  - uncaught errors are written to `Crash.log`;
  - repeated errors are logged once a minute, with a count;
  - memory use is logged every two minutes: the app's, .NET's part of it, the graphics card's and the PC's;
  - opening an event no longer logs errors when nothing's wrong, nor a camera that isn't plugged in a line every 4 s.
- Builds are labelled BIRD (e.g. 2.79.1.925-BIRD), and `Installer\build-msi.ps1` makes an MSI like the official one.

## Only in upstream

**Not taken**
- REST API (`/api/v1`) with a console and sandbox. It includes web users and roles, and remote control of the whole window.
- Seeder, formerly Brackets: a bracket engine and web app, with a Node.js build.
- Stages as a status icon instead of a tab.
- All result types in one Results tab.
- Upstream's own auto-runner time display (this version has its own).
- Empty round and stage work.
- ArUco detection on every captured frame instead of the display's thumbnail (`f3c9654e`), with the restructuring of the ArUco code it builds on and their tests (`Timing.Tests`), and what's been built on it since: crossings checked before they reach the race (`8da745eb`), laps added by hand giving way to ArUco's during an ArUco race (`8e4c24c1`, which needs provisional laps), the event's minimum lap time applied to ArUco laps (`5b85fc05`) and the manual's ArUco section (`69199148`). Left for later, when ArUco timing is tried again.
- Separate output folders for the ffmpeg platform's two targets (`6a7c6aa8`), a fix for a solution build error this version doesn't get.
- Track data for the website's track editor (`9a907991`, `01051cc9`, `a29273dd`): walls, a scale for each axis, roll, legs and a launch run on a track's elements, with the description and other fields the website keeps. It also takes track upload out of the app and changes how folders are opened on Windows. A track from the website with a wall in it won't load in this version.
- Provisional laps (`5298c24b`): a lap added by hand while a race runs is offered to the primary timing system first, which can drop it as one of its own. No timing system in this version would take them: upstream's ArUco timing does, since `8e4c24c1`.
- Mac fixes: video file filtering (`91562a2d`), fractional capture rates (`d439c990`), and which ffmpeg libraries go into each platform's release (`3f7ca2a8`, `5a4f10e8`).
- ffmpeg frame rates read and written the same way whatever the PC's regional settings (`85a3a0a8`). It's for capture and recording through ffmpeg on Windows and Linux; this version is used with Media Foundation.
- A comment on a track's time of day (`0fc2927c`).

## Taken from upstream with changes

- *Final Results!* (`9a682e28`): as its own tab, without restoring deleted stages, and with the review-PC rules.
- *bug fixes + empty stage* (`29c40c56`): the sheet pilot-name fix and RotorHazard lean mode only.
- *fix for all rounds in one column* (`173b96b5`): the sheet part only.
- *fixes for sheets!* (`ef3aa862`), *Bug fixes from logs* (`7b936d05`) and the seek clamp (`c9f388b2`): adapted to this version's code.
- *More shortcut keys* (`b9a6d536`): the tab shortcuts go to this version's separate result tabs, and on a review PC the ones for tabs it hides do nothing.
- *Next Race* number (`5960fd61`): the Next button stays hidden on a review PC.
- ArUco marshalling (`7620c8ce`): its marshal editor keeps this version's sector times.
- *Big Translation update* (`098febfc`): without the strings for the upstream screens left out (empty round options, Seeder).
- Upstream's `8d355658` (user settings overwrite) and `c2ce8580` (PR 86) are already here in another form.
