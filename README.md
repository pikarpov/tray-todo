# Tray Todo

A tiny to-do list that lives in the Windows system tray. Click the icon and a small popup opens above the clock,
like the Wi-Fi and volume flyouts. Type your tasks and tick them off. Click away and it's gone.

## Features

- **Line-by-line editing:** each task is a checkbox and a line of text.
  - `Enter` adds a task.
  - `Ctrl+Enter` checks it.
  - `Alt+↑/↓` reorders.
- **Daily rollover:** unfinished tasks move to the next day. Finished ones stay crossed off under the day you did them.
- **History:** finished tasks grouped by date. Untick one to bring it back.
- **Native look:** follows Windows light/dark mode and your accent color.
- **Spell check:** uses the Windows spell checker. "Add to dictionary" saves to your Windows dictionary.
- **Plain-text storage:** tasks are saved in `%APPDATA%\TrayTodo\tasks.md` as Markdown checklists, so you can read, edit or sync them.
- **Startup:** starts with Windows and is listed in the Start menu.

## Requirements

- Windows 10 or 11
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)

## Build

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

From WSL, `./build.sh` builds with the Windows SDK, installs to `%LOCALAPPDATA%\Programs\TrayTodo` and restarts the app.

## Tip

Windows 11 hides new tray icons in the `^` overflow. To keep this one visible, go to
**Settings → Personalization → Taskbar → Other system tray icons** and turn **TrayTodo** on.

## License

MIT — see [LICENSE](LICENSE).
