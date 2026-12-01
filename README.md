# Tray Todo

A minimal to-do list that lives in the Windows notification area. Click the tray icon and a small dark
popup opens above the clock with today's tasks. Click anywhere else and it hides again.

## Behavior

- **Today:** each line has a checkbox and editable text. Checked tasks are crossed off but stay in today's list.
- **New day:** unchecked tasks move to the new day. Checked tasks stay attached to the day you finished them.
- **History** (clock icon): finished tasks grouped by date, newest first. Unchecking a task there brings it back to today.
- **Saving:** changes save automatically.
- **New lines:** there is always one "Add a task" line at the bottom, even while you type the task above it. `Enter` moves to it.
- **Startup:** the app starts with Windows (toggle in the right-click menu). It also adds a "Tray Todo" Start menu entry, so you can launch it from Windows search; launching it while it runs opens the popup.
- **Look:** follows Windows light/dark mode and your accent color, and updates live when either changes.
- **Spell check:** uses the Windows spell checker. Right-click an underlined word for suggestions. Tasks containing Cyrillic are checked as Russian, everything else in the Windows display language. "Add to dictionary" saves the word to your Windows user dictionary (`%APPDATA%\Microsoft\Spelling\<lang>\default.dic`), shared with other apps that use the Windows spell checker.

## Keys

| Key | Action |
|---|---|
| `Enter` | New line below (splits the line if the cursor is mid-text) |
| `Ctrl+Enter` | Toggle the checkbox |
| `Backspace` on an empty line | Delete it |
| `↑` / `↓` | Move between lines |
| `Alt+↑` / `Alt+↓` | Reorder the task |
| `Esc` | Close the popup |

## Data

Tasks are stored in plain Markdown at `%APPDATA%\TrayTodo\tasks.md`, newest day first:

```markdown
# 2026-12-01
- [ ] carried-over task
- [x] finished today

# 2026-11-30
- [x] finished yesterday
```

You can edit this file by hand or sync it. Edits are picked up the next time the popup opens.

## Build (from WSL)

You need the .NET 10 SDK on Windows: `winget.exe install Microsoft.DotNet.SDK.10`.

```bash
./build.sh            # publish to %LOCALAPPDATA%\Programs\TrayTodo and launch
./build.sh --no-run
```

## Keep the icon visible (Windows 11)

New tray icons go into the hidden `^` overflow by default. To keep this one next to the network and volume icons,
go to **Settings → Personalization → Taskbar → Other system tray icons** and turn **TrayTodo** on.
