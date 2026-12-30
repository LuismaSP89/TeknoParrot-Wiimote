# TeknoParrot-Wiimote (TPWiimote)

**Use real Wii Remotes as light guns in TeknoParrot.** The IR pointer moves the crosshair and the
buttons are trigger, reload, start, coin... Up to 4 remotes, with rumble, shake-to-reload and
shoot-off-screen-to-reload.

*Léelo en castellano: [README.es.md](README.es.md)*

It is an unofficial add-on. It does not modify any TeknoParrot file and installs no drivers:
everything lives in one `Wiimote` folder inside your TeknoParrot folder. Delete the folder to
remove it.

## How it works

The remotes are **not** paired with Windows. TPWiimote talks directly to a Bluetooth USB adapter
that has the WinUSB driver, with its own small Bluetooth stack. It is the same setup used by the
"Bluetooth passthrough" of Dolphin and Cemu, so if you already have that working you need nothing
else, and remotes already paired there are recognised automatically.

A small launcher starts TeknoParrot with the add-on loaded inside it (a .NET startup hook). The
add-on feeds the gun position and buttons to TeknoParrot through the same path its own RawInput
mouse support uses.

## Features

- IR pointer as light gun for players 1 to 4, with a 4-corner calibration that stays accurate
  wherever you stand.
- Buttons mapped per game by the names shown in TeknoParrot's controls screen. Defaults included
  for several games, editable in an ini file.
- Reload by shooting off-screen or by shaking the remote (accelerometer).
- Rumble while the trigger is held (bursts or single pulses, configurable per game).
- Game-driven rumble where the game's own signal is known: it is read (read-only) from the game's
  memory, so the remote rumbles when the cabinet gun would, and also when the cabinet's seat
  rumble or air blast would fire. Luigi's Mansion Arcade, The House of the Dead: Scarlet Dawn,
  Deadstorm Pirates, Sailor Zombie, Dark Escape 4D, Time Crisis 3, 4 and 5, Razing Storm, Too Spicy,
  Terminator Salvation, Haunted Museum I and II, Castlevania: The Arcade and Lethal Enforcers 3 for
  now; more games can be added with a few lines in the ini. One entry can cover several versions
  of the same game (Time Crisis 3: Japan, export and US).
- D-pad usable for things like the ship's wheel in Deadstorm Pirates.
- Fix for fixed-resolution games on 4K screens: Luigi's Mansion Arcade opens in a corner at a
  quarter of the screen and ignores input on a 4K desktop. TPWiimote makes Windows scale it to
  full screen automatically, with no registry tweaks or batch files.
- If the game stays minimized or behind TeknoParrot at start-up (TeknoParrot then ignores both the
  pointer and the buttons), it is brought to the front.
- Windows HDR is turned back on after games that change the display mode and leave it off.
- Haunted Museum II quits with "MOVIE READ_ERROR" when the Indeo 5 video codec is missing: it is
  registered for your user when the game is launched, with nothing to install.
- Reuses, read-only, the remotes already paired in Cemu and Dolphin on the same adapter.

## Requirements

- Windows 10/11 and TeknoParrot 2.x. Made and tested with TeknoParrot 2.0.0.205.
- A Bluetooth USB adapter with the **WinUSB** driver (installed with Zadig, as described in the
  Dolphin wiki for "Bluetooth Passthrough"). Tested with the Wii's own Bluetooth module
  (`057e:0305`). Other adapters that work with Dolphin's passthrough should work but are untested.
  Note that an adapter with the WinUSB driver can no longer be used by Windows as normal Bluetooth.
- A sensor bar (any kind, it is just two infrared lights).
- Gun games set to `Input API = RawInput` in TeknoParrot.
- .NET 8 runtime or later, only for the test and calibration tool `TPWiimote.exe`.
- Dolphin and Cemu closed while you play: only one program can use the adapter at a time.

## Install

1. Download the zip from [Releases](../../releases) and extract it so that you get
   `TeknoParrot\Wiimote\TeknoParrotWiimote.exe`.
2. Run `Wiimote\TPWiimote.exe`. It shows whether the adapter was found. Press a button on a remote
   that is already paired, or press `S` and then the red SYNC button of a new remote.
3. Press `C` to calibrate: aim at each corner of the screen when asked and press B.
4. Close it (`Q`) and start TeknoParrot with `Wiimote\TeknoParrotWiimote.exe` instead of
   `TeknoParrotUi.exe`. Launch a game and press a button on the remote.

Frontends such as LaunchBox: point them to `Wiimote\TeknoParrotWiimote.exe` with the same
arguments (`--profile=...`); they are passed through unchanged.

## Default buttons

| Remote | Game |
|---|---|
| B (trigger) | shoot |
| A | reload or secondary button |
| + | player start |
| - | coin |
| Shoot off-screen, or shake | reload, in games that have a reload button |

Everything is configured in `Wiimote\TPWiimote.ini`, which is created on first run and documents
every option. Changes apply when the next game starts.

## Tested games

Tested by the author with real hardware: The House of the Dead 4, House of the Dead Scarlet Dawn,
Dark Escape 4D, Deadstorm Pirates, Sailor Zombie, Luigi's Mansion Arcade, Time Crisis 3, 4 and 5,
Razing Storm, Too Spicy, Terminator Salvation, Jurassic Park, Haunted Museum I and II,
Castlevania: The Arcade, Lethal Enforcers 3 and Point Blank X. A mapping is also included for
Silent Hill: The Arcade. Other RawInput gun games should work with the generic rules; the log
lists the game's button names so you can map them.

Some of them need a tweak of their own (Point Blank X's ticket dispenser, the gun calibration in
Time Crisis 3's service menu...): see the manual, `LEEME.txt` (in Spanish).

Time Crisis 4 (and the other gun games of TeknoParrot's PCSX2x6 emulator): if there is no crosshair
and aiming does not respond, add `jvsmode=lightgun` to the `[data]` section of the game's `.acgame`
file. Without that line the emulator may not treat it as a gun game.

## Limitations

- The interface, the ini file and the log are in Spanish (the manual is `LEEME.txt`).
- In games without a known signal, rumble follows the trigger, not the game: TeknoParrot does not
  expose the cabinet's gun recoil. The known signals are tied to specific versions of each game.
- It relies on TeknoParrot internals. If a TeknoParrot update changes them, the add-on disables
  itself and says so in `Wiimote\TPWiimote.log`; TeknoParrot keeps working normally.

## Troubleshooting

Look at `Wiimote\TPWiimote.log`. `TPWiimote.exe adaptadores` lists the adapters it can see. The
most common causes are: TeknoParrot was not started with `TeknoParrotWiimote.exe`, the adapter is in
use by Dolphin or Cemu, or the game window is not in the foreground.

## Building

You need the .NET 8 SDK on Windows. Run `compilar.cmd`; the result is in `dist\`. Tests:
`sh probar.sh 1` from Git Bash. The design, the TeknoParrot internals it depends on and how to
adapt it to a new TeknoParrot version are explained in [DESARROLLO.md](DESARROLLO.md) (Spanish).

## Credits and license

Created by **LuismaSP89**, developed with AI assistance (Claude).

The Bluetooth host is a C# port of the Wii Remote Bluetooth passthrough in the
[LuismaSP89/Cemu](https://github.com/LuismaSP89/Cemu) fork, which derives from CemuX and
[Cemu](https://github.com/cemu-project/Cemu). Thanks to the Dolphin and Cemu projects.

The memory locations of the games' rumble signals were found by argonlefou for
[DemulShooter](https://github.com/argonlefou/DemulShooter) and
[U-Shoot](https://github.com/argonlefou/U-Shoot); no code from those projects is used here. Finding
PCSX2x6's emulated memory through its exported `EEmem` variable is m33ts4k0z's idea, taken from U-Shoot.

Licensed under the [Mozilla Public License 2.0](LICENSE).

This project is not affiliated with or endorsed by TeknoParrot or Nintendo. It contains no
TeknoParrot code and no game files. Wii is a trademark of Nintendo.
