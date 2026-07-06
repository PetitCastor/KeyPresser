# KeyPresser

A tiny tray app that presses a key for you, so 30 Minutes of Oxygen doesn't become 30 minutes of AFK-kick.

## Why

Star Citizen boots you for being idle. Tabbing out to alt-tab back and mash `W` every few minutes is annoying and you will forget. This sits in your tray, taps a key on a timer, and gets out of your way.

It sends real hardware scan codes (not VK messages), held down for a few ms — Star Citizen's raw/DirectInput reader ignores same-tick key events, so a plain `keybd_event` press does nothing. This one actually registers.

## Use

0. [Download KeyPresser.exe](https://github.com/MathieuPaul/KeyPresser/releases/latest/download/KeyPresser.exe) — no build needed.
1. Run `KeyPresser.exe`. It lives in your system tray — look for the little ring icon.
2. First run drops a `config.ini` next to the exe:
   ```ini
   ; Key = single character or name (F1-F24, SPACE, ENTER, TAB, arrows, etc.)
   Key=W
   ; Seconds between presses
   IntervalSeconds=300
   ; How long to hold the key down, milliseconds (Star Citizen needs ~100)
   HoldMs=100
   ; Optional process to focus before pressing (e.g. StarCitizen). Blank = active window.
   TargetProcess=
   ```
3. Edit it, then right-click tray icon → **Reload config**. No restart needed.
4. Right-click menu also has: **Pause/Resume**, **Trigger now**, **Open config folder**, **Exit**.

The ring fills up as the next press approaches and flashes green when it fires. Tooltip shows last/next fire time.

Set `TargetProcess=StarCitizen` if you want it to focus the game window before pressing — lets it work while you're tabbed away.
