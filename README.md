# Tray Todo

A tiny to-do list that lives in the Windows system tray. Click the icon and a small popup opens above the clock,
like the Wi-Fi and volume flyouts. Type your tasks and tick them off. Click away and it's gone.

<p align="center"><img src="docs/screenshot.png" alt="Tray Todo popup in dark and light mode" width="720"></p>

## Features

- **Line-by-line editing:** each task is a checkbox and a line of text.
  - `Enter` adds a task.
  - `Ctrl+Enter` checks it.
  - `Ctrl`+click a web address in a task to open it.
- **Undo:** deleting a task shows **Undo** in the footer for a few seconds (or press `Ctrl+Z`).
- **Drag to prioritize:** grab the handle that appears when you hover a task and drag it up or down.
  The row lifts out and follows your cursor, and the other tasks slide aside. `Alt+↑/↓` does the same from the keyboard.
- **Nothing hidden:** when a long list has more above or below, the edge fades out with a small arrow you can click to scroll.
- **Daily rollover:** unfinished tasks move to the next day. Finished ones stay crossed off under the day you did them.
- **History:** finished tasks grouped by date. Untick one to bring it back.
- **Repeating tasks:** right-click a task (or press `Ctrl+R`) and pick the days it comes back on, with an optional last day. Each day you finish it is kept in History. Missed days don't pile up. On its off days it waits under "Repeating, not today". Stop repeating before deleting it.
- **Pin:** the pin button keeps the popup open on top while you work in other windows. Drag its title to move it
  anywhere. Esc or the tray icon still closes it, and it opens in its corner again next time.
- **Native look:** follows Windows light/dark mode and your accent color.
- **Accessible:** follows Windows text size and contrast themes, and labels every control for screen readers.
- **Spell check:** built on the Windows spell checker, so it uses the same languages and dictionaries as the rest of Windows.
  - Misspelled words are underlined. Right-click one for suggestions.
  - **Add to dictionary** saves a word, such as a company or product name, to your Windows user dictionary.
    Other apps that use the Windows spell checker share that dictionary.
  - **Ignore all** skips a word until the app restarts.
  - Each task's language is picked automatically: Russian if it contains Cyrillic, otherwise your Windows display language.
- **Plain-text storage:** tasks are saved in `%APPDATA%\TrayTodo\tasks.md` as Markdown checklists, so you can read, edit or sync them.
- **Startup:** starts with Windows and is listed in the Start menu.
- **Light:** under 10 MB of RAM and no CPU while it waits in the tray.

## Install

Download an exe from the [latest release](https://github.com/pikarpov/tray-todo/releases/latest):

| File | Size | Needs |
|---|---|---|
| `TrayTodo-standalone.zip` | ~60 MB | Nothing: unzip and run `TrayTodo.exe` |
| `TrayTodo.exe` | ~0.7 MB | [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) |

Put the exe somewhere permanent, such as `%LOCALAPPDATA%\Programs\TrayTodo\`, and run it. On first run it sets itself up to
start with Windows and adds a Start menu entry. The exe isn't code-signed, so Windows SmartScreen may warn the
first time. To run it anyway, click **More info → Run anyway**.

Requires Windows 10 or 11.

## Build

Open `TrayTodo.slnx` in Visual Studio, or from the command line:

```powershell
dotnet publish src/TrayTodo -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

From WSL:
- `scripts/build.sh` builds with the Windows SDK, installs to `%LOCALAPPDATA%\Programs\TrayTodo` and restarts the app.
- `scripts/release.sh` builds both release downloads into `release/`.
- `scripts/test.sh` runs the unit tests (`tests/TrayTodo.Tests`).

## Tip

Windows 11 hides new tray icons in the `^` overflow. To keep this one visible, go to
**Settings → Personalization → Taskbar → Other system tray icons** and turn **TrayTodo** on.

## License

MIT — see [LICENSE](LICENSE).
