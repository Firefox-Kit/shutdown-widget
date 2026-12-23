# Shutdown Widget

A desktop widget that shuts down your Windows PC at the time you set and shows an alert before it does. It is a single executable with nothing to install and no external libraries.

## Features

- It is a clock until you click it, then it shows the time left until the shutdown, next to the current time.
- One-time shutdowns for a day you choose and weekly schedules are in one list. Add as many of both as you like, and turn them on and off with a switch.
- Skip just today's run of a weekly schedule.
- Get an alert from 1 minute to 23 hours 59 minutes before the shutdown, and cancel right there.
- Shutdowns are registered in Windows Task Scheduler, so they survive closing the widget or restarting the PC.
- Apps are not forced to close. If a document is unsaved, Windows may stop the shutdown.

## Requirements

- Windows 11 (the only version it was tested on)
- .NET Framework 4.x (included in Windows 11)

## Install

1. Download `ShutdownWidget.exe` from [Releases](../../releases).
2. Move it to the folder where it will stay, then run it. If you move it later, start the widget once so that the alert tasks point to the new location.
3. To start it with Windows, turn on **⋯** → **Start with Windows**.

The executable is not code-signed, so Windows SmartScreen may show a warning. If you prefer, build it yourself as described below.

## Use

| To do this | Do that |
|---|---|
| Open or close the list | Button below the clock (Esc closes it, too) |
| Add a one-time shutdown | **Add schedule** → **Once**. The date is today; click it to open a calendar. |
| Add a recurring schedule | **Add schedule** → **Repeat** |
| Turn a shutdown on or off | Switch on its card |
| Change the time, date or alert, or delete it | Pencil and trash buttons on its card |
| Skip only today's recurring run | **Skip today** on its card (**Undo** brings it back) |
| Switch between the clock and the time left | Click the big number (while a shutdown is on) |
| Resize | Drag an edge of the widget |

A one-time shutdown runs once, on the date you choose (up to a year ahead). If the time has already passed, a red warning appears, and you cannot save until you change the time or the date. After it has run, its card stays in the list, turned off. If you turn it on again, it runs the next time the clock shows its time, and it asks first if that is tomorrow.

The clock and the button below it show one-time shutdowns of today and tomorrow, and recurring ones of today. Later ones are in the list, with their date.

### Several shutdowns on the same day

If you add or turn on a shutdown for a day that already has one, or change its time, a window asks which one to use. The widget does not decide on its own.

| Same day | If you use the new one | If you keep the current one |
|---|---|---|
| New one-time shutdown and another one | The other one is turned off. | The new one is not added. |
| New one-time shutdown and a recurring schedule | The schedule skips that day only. | The new one is not added. |
| New recurring schedule and a one-time shutdown | The one-time shutdown is turned off. | The new schedule skips that day only. |
| New recurring schedule and another one | The shared days are removed from the other schedule. | The shared days are removed from the new schedule. |

- If the times differ, **Use both** keeps both. The time left then stands for the one that comes first, and the button below the clock names both, as in `Today 21:00, 22:00`.
- If a recurring schedule skips a later day, its card says so, as in `Skipped Mon, Dec 28`. **Undo** next to it brings that day back.
- **Cancel**, or closing the window, changes nothing.
- A schedule that has no days left is turned off. Removed days do not come back on their own: edit the schedule to add them again.
- If two shutdowns for the same time already exist when the widget starts, it asks then, too. **Decide later** keeps both and asks again at the next start.
- A switch turns off only the shutdown on its card. Canceling in the alert stops everything set for that time. **Turn off schedule** in the alert of a recurring schedule also turns that schedule off for the future.

## Data and removal

Settings, schedules and the log are stored in `%LOCALAPPDATA%\ShutdownWidget`. Nothing is sent anywhere.

To remove the widget:

1. Turn off everything in the list. This also removes their tasks from Task Scheduler.
2. Turn off **⋯** → **Start with Windows** and close the widget.
3. Delete `ShutdownWidget.exe` and the folder `%LOCALAPPDATA%\ShutdownWidget`.

## Build

It uses the C# compiler that ships with Windows, so there is nothing to install.

```powershell
.\build.cmd
```

## Known limits

- A scheduled shutdown does not run while you are signed out.
- If the PC was asleep at the shutdown time, it does not shut down after waking up.
- Where Task Scheduler cannot be used (company policy, for example), the widget runs the shutdown itself and has to stay open.

## License

[MIT](LICENSE)
