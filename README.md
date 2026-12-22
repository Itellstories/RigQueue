# Task Deck

A Windows desktop app that shows what Task Manager shows, and runs a queue of commands, scripts and tests on this PC and the devices connected to it.

## What it does

**Queue**
- Runs jobs in order, with as many side by side on each device as you allow.
- Starts a job after another one succeeds, at a set time, or only when CPU, GPU or free memory allow it. A waiting job doesn't block the ones behind it.
- Pauses, stops, retries and reorders jobs, and sets time limits. Stopping a job ends everything it started.
- Shows live output, exit codes, CPU time, peak memory and how long a job usually takes.
- Keeps the PC awake while jobs run. Closing the app stops running jobs; the rest of the queue is saved.

**Devices**

| Device | How it connects | Where the command runs |
|---|---|---|
| This PC | | Command Prompt or PowerShell |
| Android phone | Found by itself over USB. Needs USB debugging and the Android SDK platform tools (`adb`) | On the phone, or on this PC with `ANDROID_SERIAL` set |
| Linux, Mac or Windows computer | SSH with a key. *Set up sign-in* helps with that | On that computer |
| Anything plugged in (board, camera, drive) | *Add to queue* on the Devices page | On this PC, one job at a time, with `TASKDECK_DEVICE_ID` and `TASKDECK_PORT` set |

**Monitoring**
- CPU (each thread too), memory, disks, network and GPU, with up to 15 minutes of history. The graphs mark when each job ran.
- Processes, startup apps, users and services, with the usual actions. Each process shows which job started it.

Not included: Task Manager's App history page, and network use per process, which Windows only gives to administrators.

## Get it

GitHub builds the app on every push. Open the latest run under **Actions** and download **TaskDeck**. To publish a version on the Releases page, push a tag:

```
git tag v1.0.0
git push origin v1.0.0
```

The app isn't code-signed, so Windows SmartScreen or your antivirus may check it the first time.

## Build it yourself

Needs the .NET 9 SDK on Windows. There are no other dependencies.

```
dotnet run --project App
dotnet run --project Tests
```

Some tests run commands through Git Bash to stand in for a Linux computer, so they need Git for Windows.

The queue and job output are kept in `%LOCALAPPDATA%\TaskDeck`. Commands are saved there as plain text, so don't put passwords in them. Options: `--data <folder>`, `--theme light|dark`, `--page <name>`.

## Code

- `Core/Monitoring` reads the system
- `Core/Queue` schedules and runs jobs, and talks to devices
- `App` is the interface (WPF)
- `Tests` is a plain console program
