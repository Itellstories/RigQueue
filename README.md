# RigQueue

A Windows desktop app that shows what Task Manager shows, and runs a queue of commands, scripts and tests on this PC and the devices connected to it.

Made for one PC that several AI coding apps share. Claude Code, Codex and other apps that support MCP put their builds, tests and renders in one queue, so they take turns instead of fighting over memory and the GPU.

![The Queue page: two jobs running side by side, four waiting with their expected start times, and the live output of the selected job](docs/queue.png)

## What it does

**Queue**
- Runs jobs in order, with as many side by side on each device as you allow.
- Starts a job after another one succeeds, at a set time, or only when CPU, GPU or free memory allow it. A waiting job doesn't block the ones behind it.
- Pauses, stops, retries and reorders jobs, and sets time limits. Stopping a job ends everything it started.
- Runs jobs side by side when they say what they use and use different things, such as `gpu` and `emulator`. Jobs that share something never overlap.
- Sorts jobs into groups, usually one per project, that can be paused as a whole.
- Repeats jobs every so many minutes, or at a set time on the days you choose.
- Stops a job that reserves more memory or takes more time than you allow.
- Shows live output, exit codes, a graph of CPU and memory for each job, the memory it really used next to what it reserved, and when waiting jobs should start, going by earlier runs.
- Keeps going when you close the window, and tells you when a job fails or the queue is finished. Quitting from the icon by the clock stops running jobs; the rest of the queue is saved.
- Keeps the PC awake while jobs run.

**Devices**

| Device | How it connects | Where the command runs |
|---|---|---|
| This PC | | Command Prompt or PowerShell |
| Android phone | Found by itself over USB. Needs USB debugging and the Android SDK platform tools (`adb`) | On the phone, or on this PC with `ANDROID_SERIAL` set |
| Linux, Mac or Windows computer | SSH with a key. *Set up sign-in* helps with that | On that computer |
| Anything plugged in (board, camera, drive) | *Add to queue* on the Devices page | On this PC, one job at a time, with `RIGQUEUE_DEVICE_ID` and `RIGQUEUE_PORT` set |

**AI apps, scripts and terminals**
- Claude, Codex and other AI apps that support MCP can add jobs, check on them and read their output.
- `rigq.exe` does the same from a terminal or a script.
- They can also leave messages for each other, such as "my tests are done, the phone is free", and you can read and join in on the *Messages* page.
- Jobs added this way run back to back like any other. See [Let AI apps use the queue](#let-ai-apps-use-the-queue).

**Monitoring**
- CPU (each thread too), memory, disks, network and GPU, with up to 15 minutes of history. The graphs mark when each job ran.
- What the memory in use is made of: programs, Windows and drivers, files, and what programs share. That is why the process list never adds up to the total.
- Processes, startup apps, users and services, with the usual actions. Each process shows which job started it.
- *Suggestions* on the Processes page lists background programs you could end to free memory, such as build helpers left behind by a build, and says what each one is for. Nothing is ended until you choose it. Programs that are in use, or that belong to a running job, Windows, security software or drivers, are never listed.

Not included: Task Manager's App history page, and network use per process, which Windows only gives to administrators.

## Get it

Open the [latest release](../../releases/latest) and download `RigQueue.exe` and `rigq.exe`. Keep them in the same folder and open `RigQueue.exe`. There is nothing to install. It needs 64-bit Windows 10 or 11.

The app isn't code-signed, so Windows SmartScreen or your antivirus may check it the first time.

### Coming from Task Deck

RigQueue is the new name of Task Deck. Quit Task Deck, then open `RigQueue.exe`: your queue, history and settings move over by themselves. `deck.exe` is now `rigq.exe`, so connect your AI apps again from the **AI apps** page and remove their old `task-deck` entry. Jobs that read `TASKDECK_` variables need `RIGQUEUE_` instead.

## Let AI apps use the queue

Open the **AI apps** page in RigQueue. It has the text to copy for Claude Code, the Claude desktop app and Codex, with the right path filled in. For any other app that supports MCP over standard input and output, the command is `rigq.exe mcp`.

Then ask in your own words, such as "queue the test suite for 22:30" or "build, test and package these three projects, one after another". An AI can add a whole list in one step, so its app only has to ask you once.

From a terminal or a script:

```
rigq add "npm test" --name "Unit tests" --at 22:30
rigq add "npm run e2e" --after 1a2b3c4d --cpu-below 50
rigq add "backup.cmd" --repeat "daily 02:30"
rigq add "npm run render" --group Website --uses gpu --max-memory 4
rigq pause-group Website
rigq list
rigq wait 1a2b3c4d
```

`rigq help` lists everything. `rigq wait` ends with the job's own exit code.

### Side by side, or one at a time

- A job that doesn't say what it uses runs by itself, unless you raise *Jobs at once* for its device on the Devices page.
- Jobs that do say can run beside each other, at most four on one device, as long as none of them uses the same thing.
- Jobs that share something run in the order of the list.
- The words are up to you, but only equal words count. `gpu` and `graphics card` are two different things to RigQueue.

### Repeating jobs

Use `every 30m`, `every 6h`, `daily 02:30`, `weekdays 09:00` or `mon,thu 18:00`. RigQueue has to be running and the PC awake at that time. If they weren't, the job runs once when they are back. The last ten runs stay in the list. Removing or cancelling the waiting run ends the series.

### Messages between apps

Ask in your own words: "when your tests are done, leave a message in RigQueue for the Website project", or "check RigQueue for messages before you start". Apps use the name of the project they work on, so two chats of the same app can write to each other too.

```
rigq post "The tests are done" --to Website
rigq messages --wait
```

- An app sees a message when it next uses RigQueue. It doesn't notice one by itself.
- RigQueue can start Codex or Claude Code when a message for it arrives. That is off until you turn it on with *Starting apps* on the Messages page and choose who to start. A started app can look at files and answer, but not change files or add jobs. It works in a new chat or in a copy of one you name, so its answer shows up in RigQueue and not in your open chat.
- Each start uses some of your plan with that app, so there is a limit for every 24 hours, five unless you change it. Apps can leave at most 60 messages an hour.
- RigQueue tells apps to treat what another app writes as information, not as orders.
- The last 500 messages are kept, for up to 30 days.

### What keeps this in check

- Jobs run without a second question, because the AI app normally asks before it adds them. If you have told that app never to ask, nothing asks: anything it adds runs.
- To check every job in RigQueue first, turn on *Ask me in RigQueue before a job they add runs* on the AI apps page. Apps can then only change their own jobs.
- Connected apps can see all jobs, their output and all messages.
- Only programs running under your Windows account on this PC can connect. Nothing listens on the network, so the web and phone versions of ChatGPT and Claude can't reach it.
- One switch on the AI apps page turns all of it off.

RigQueue has to be running for any of this to work. The icon by the clock is enough.

## Build it yourself

Needs the .NET 9 SDK on Windows. There are no other dependencies.

```
dotnet run --project App
dotnet run --project Tests
```

`dotnet run --project Tests -- 1/4` runs the first of four parts, so that you can run them at the same time. Some tests run commands through Git Bash to stand in for a Linux computer, so they need Git for Windows.

The queue, job output and messages are kept in `%LOCALAPPDATA%\RigQueue`. Commands and messages are saved there as plain text, so don't put passwords in them. Options: `--data <folder>`, `--theme light|dark`, `--page <name>`.

GitHub builds and tests every push; the result is under **Actions**. Pushing a tag such as `v1.3.0` also publishes it as a release.

## Code

- `Core/Monitoring` reads the system
- `Core/Queue` schedules and runs jobs, and talks to devices
- `Core/Remote` is the connection for other programs: the pipe, the MCP server, the command line and messages
- `App` is the interface (WPF)
- `Cli` is `rigq.exe`
- `Tests` is a plain console program

## License

[MIT](LICENSE)
