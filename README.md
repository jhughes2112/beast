![Beast in action](readme/beautyshot.jpg)

**It's your new favorite agent harness.**

Each Beast instance run manages a workflow of LLM agents **sandboxed in Docker**, driven from a polished terminal UI on Windows, macOS or Linux. The model can read, write, run shells, browse the web, and hand off work to other agents. The only way it can reach outside the sandbox goes through a `host_command` tool, guarded by the **HallMonitor**: you decide the trust level (Ask, Block, Allow) and if you configure a Jev-style Decider model, it auto-approves safe commands and asks you only when it isn't sure.

**You own the model routing.** Every agent is a *Role*: an ordered list of models to try, the tools it may call, and its prompt. Put a cheap local model first and fall back to a premium API model only when you need it.

**Bring the plan you already pay for.** Beast runs on a **ChatGPT subscription** or a **Claude subscription**, and on **any per-token API endpoint**, including local servers. And you decide which does what.  When a subscription hits its usage limit, Beast continues with the next model automatically.  If you're rate limited, it retries or falls back to another model.

---

## Quick start

**Getting Started:** 
1. Install Docker Desktop.  
2. Run `build.bat` (Windows) or `./build.sh` (Mac, Linux)
3. The build installs `beast` to `~/.local/bin` (`%USERPROFILE%\.local\bin` on Windows), the same place Claude Code installs `claude`. If that folder is not on your PATH yet, the build says so; add it
4. cd /wherever/you/want/to/work
5. beast
 
Notes: The build makes a native executable for the machine it runs on, in `bin/` next to the build script. Windows needs the .NET 11 SDK and the Visual Studio C++ build tools; macOS needs the .NET 11 SDK and the Xcode command-line tools (`xcode-select --install`); Linux builds inside a Docker container and needs nothing else. On a Mac, Podman works in place of Docker Desktop.

First launch will open the config picker automatically. Use /config to get back there later.

---

## Recent changes

- **HallMonitor** — a new decider role judges every command the agent wants to run on your host as allow, block or unsure, and only unsure ask for confirmation
- **HallMonitor auto calibration** — a decision model it hasn't used before is calibrated against a built-in allow/deny command set
- **`host_command` tool** — Beast attempts to work on your local machine safely (no guarantees, your security posture is your responsibility)
- **Cross-platform builds** — Windows, Mac, Linux, amd64, arm64
- **Session launcher** — resume and control is much simpler now
- **`sessionsDir` setting** — configurable location for worktree checkouts and conversation logs, so you can move it from `~/.beast/` to a drive with more space
- **Decider model support**
- **`/clear` and auto-resume**
- **Improved role prompts**
- **`settings.json`** — API keys are separated from prompts, tools, and decider config files so they can be edited or deleted and regenerated automatically.
- **Smarter `commit_and_rebase`** — picks up your git identity from the git folder
- **GPU-accelerated Chromium** — headless screenshots now take seconds not minutes on machines with a GPU.  Mac will still be slow unless screenshots are taken via host_command, there's no GPU support in Docker.
- **Vulkan 1.4 container** — uses lavapipe CPU driver so you can do headless dev on graphical apps inside the sandbox
- **Lingering media** — images stay in context until new images are requested, keeping the prefix cache warm.
- **Multi-image tool calls** — `inspect_media` takes several images at once with a `max_dimension` the model controls, with drag and drop support
- **Repeatable page screenshots** — `browser_screenshot` runs any page for an exact number of timesteps, with its clocks, CSS animations, timers and random numbers controlled, and gives the same bytes every time
- **Usage-limit auto-resume** — when a subscription window runs out, or an API is rate limited, Beast waits for the reset and continues the turn by itself.
- **OpenRouter batch model** — `:batch` aren't supported, so they're filtered out now
- **Repeatable runs** — give a model a seed and Beast removes the differences it can control, so a change you make is the only thing that changes the run. See [Repeatable runs](#repeatable-runs)
- **Plain `fetch_url`** — it downloads like curl, makes readable views in code (an HTML page's text and tag outline, a PDF's text, a binary file's type) and lists the files. No model reads the page, so the result is the same whenever the page is
- **A seed per turn** — a seeded run adds one to the seed for each model reply already in the conversation. With one seed on every request, a run that copied one turn into its context repeated it 27 times
- **Steadier `curl` output** — per-request headers like `age` and `cf-ray` are removed from HTTP responses in seeded runs, because they differ on every request and pushed runs apart
- **Output ask retries** — a server that refuses a request only because Beast asked for too much output now gets a smaller ask, even if it refuses mid-stream. These used to look like a full context, which stalled small conversations

---

## `/config` — endpoints, models, web search

<!-- SCREENSHOT: readme/config-endpoints.png — the /config home screen showing endpoints + the web search section -->
![The /config screen](readme/config-endpoints.png)

Pick from 27 built-in endpoint presets or bring your own URL. Beast then **discovers what it serves automatically**.

<!-- SCREENSHOT: readme/config-models.png — the model list for an endpoint, newest first, showing age/context/price/modality columns -->
![Choosing models](readme/config-models.png)

Models sort newest-first. `space` toggles, `Enter` edits a value, type to filter, `Esc` saves.

- **Blank means auto** — anything left empty is re-discovered every launch, so nothing goes stale.
- **Only what can't be discovered gets saved.** Your `settings.json` stays tiny.
- **Disabling isn't forgetting** — a switched-off model keeps its settings.

**Web search** lives on the same screen. Six providers supported. Beast uses the **cheapest one enabled** and falls through to the next if it fails.

---

## `/role` — assign models and fallback order

<!-- SCREENSHOT: readme/role.png — the /role editor showing a role name with arrows and its ordered model list -->
![The /role editor](readme/role.png)

`←→` switch role · `↑↓` pick a model · `+`/`-` move it up or down · `Esc` saves.

The first model that's available (and the context fits) gets the next turn. Providers can be flaky, but Beast keeps on going.

| Role | Job |
|------|-----|
| **Default** | Chats with you. Mostly read-only. Delegates real work. |
| **Developer** | Writes code, and if you use git, does it in an isolated worktree. |
| **Reviewer** | Checks the Developer's work. |
| **FileSubagent / WebSearch / MediaReader** | Cheap helpers that prevent context bloat in expensive models: `file_subagent` hands one file and a request to a small model with read-only tools, which returns only its answer. This lets you run small local models to do simple tasks, not pay smart model prices. |
| **HallMonitor** | (optional) Checks the safety of host commands. |

### Typical Workflow: 
Default → Assigns work to Developer → Reviewer Approve/Reject → Developer commits.

<!-- SCREENSHOT: readme/sessions.png — F10 agent tree panel open beside a live conversation -->
![The agent tree](readme/sessions.png)

---

## Sessions

When you start `beast`, it always pulls up a list of "unfinished" sessions.  You can connect and continue any existing session, or start a new one.  Be aware that where you run beast from matters.  A **bare session** sandboxes the agent right in the folder you ran it from.  A folder can have several, each with its own name and conversations, all working on the same files.  Inside a git repo you can also start a **worktree session**, which sandboxes the agent **at the root of the git repo, in its own worktree**.  That way it has access to everything without needing to reach through to the host machine as often.

**Worktrees and session logs all live under `~/.beast/` by default, not in your project.** This keeps your project folder clean and makes resuming any project on your machine simpler.  When you Finish a session you are asking Beast to **delete this worktree** because all the work has been merged (by the Developer), then delete the session.  You can control the `sessionsDir` in `$HOME/.beast/settings.json` if your main disk is low on space:

```json
"sessionsDir": "D:\\BeastSessions"
```

Caution: If you move a worktree session's folder, go to your main repo and run `git worktree repair <new checkout path>` so it knows where it lives.

`/clear` starts a new conversation and keeps the old one in the F10 list to reopen later.  You can view every version of every conversation this way.

---

## HallMonitor — approving host commands

![HallMonitor Role](readme/deciders.png)

Sometimes you want work done directly on your machine. Both the Default and Developer roles can do this with the `host_command`.

Every host command is checked with the **HallMonitor** first. If you have a Decider model configured, it will return one of three verdicts:

| Verdict | What happens |
|---------|--------------|
| **Allow** | Runs. |
| **Block** | Refused, and the agent is told why. |
| **Unsure** | Whatever you picked on the `/config` screen: *ask me*, *block it*, or *run it*. |

If you don't set up a Decider model or it's unavailable, ALL commands are considered Unsure, and will follow your instructions accordingly.  If you set it to *run it* and an LLM nukes your home directory, this is on you.

### Approvals

![Approving a host command](readme/host-popup.png)

When a command reaches you for confirmation, you make the call:

- **Always** — run this exact command without asking from now on.
- **Yes** — run once.
- **No** — refuse once.
- **Never** — refuse this exact command from now on.

Always and never answers go in `~/.beast/decisions.json`, shared by every session. Matching must be exact-string.  You can edit the file by hand, and it's re-read before every decision.  The next time a model calibrates, your decisions become part of the calibration set.

**Auto-Calibration.** The first time HallMonitor sees a model, it measures that model against a hefty built-in set of known-safe and known-dangerous commands, plus your always/never answers, to set the model's allow and block boundaries. The scores of the safe commands form one curve and those of the dangerous ones another; where their tails overlap is Unsure. A command that any question scores above 0.50 for danger is never allowed automatically. A weaker model asks more often, but is never switched off. A popup shows the calibration progress. Until calibration finishes, all commands are treated as Unsure. Results per model are kept in `~/.beast/hallmonitor.json` and may recalibrate from time to time as the algorithm changes.

**Tuning the questions.** What HallMonitor asks is in the `HallMonitor` role in `~/.beast/roles.json`. `system_prompt` is the text put before the command, and `questions` holds the multiple-choice questions. An option with `"flag": true` counts against the command. The question named `risk` is the final verdict and must exist. An edit recalibrates each model on its next use. A project's own `roles.json` can reorder the models but not change the questions.

---

## Images and files

Drag a file onto the window, or **Alt+V** to paste a screenshot. (Ctrl+V is swallowed by Windows Terminal, which is a terminal thing, not a Beast thing.)

If the current model takes images, the image goes into the conversation properly — attention runs over the real pixels, and you can keep asking about it. If it doesn't, Beast tells you which of your enabled models *do*, so you can `/model` across and resend. It won't quietly swap in a text description and pretend that's the same thing.

---

## Keys and commands

| | |
|---|---|
| `Alt` + `↑↓` / `←→` | Scroll |
| `Click` | Expand / collapse a block |
| `Ctrl+O` | Cycle detail level |
| `F10` | Agent tree |
| `Alt+V` | Paste image or files |
| `Tab` | Accept command completion |

| Command | |
|---------|---|
| `/config` | Endpoints, models, web search |
| `/role` | Model order per role |
| `/model <id>` | Switch model now |
| `/effort <level>` | Reasoning effort: none, minimal, low, medium, high, max |
| `/compact` | Compact context |
| `/clear` | Start a new conversation, keep the old one |
| `/finish` | If the current worktree is finished, delete it and remove this session |
| `/reload` `/verbose` `/quit` | |

**Exiting:** A worktree session's agent Docker container stops, but until it's removed, all temp files and work in progress is still there.  You can resume it anytime.  A bare session's container is removed on exit, since its work is already in your folder; its conversations and logs are kept, and the next launch starts a fresh container.  If you are using git worktrees, even if you delete the agent container, the worktree is still on your disk.  The Developer's job is to `commit_and_rebase` the worktree onto whatever branch it came from when work is done.  However, **Finish** means to remove the worktree, which Beast will only do if your commits are merged in.

---

## Scripting

Maybe this is useful?  Beast can be run non-interactively too.  Examples:

```bat
beast --worktree featureName -p "Add a health check endpoint"
beast --worktree none /p "Summarize the architecture"
```

`--worktree` skips the session menu and opens or creates the specific worktree session. `none` means use this folder's most recently used bare session, which is also what a non-interactive run without `--worktree` does. Dash and slash are interchangeable on the command line.  For passing in prompts, `-p` must come last because anything after it is passed in as the prompt for convenience.

The exit code of a `-p` run says how it ended:

- `0`: the model answered. The answer is on stdout.
- `1`: Beast itself failed, such as when the agent container did not start.
- `2`: the model failed and no other model could take over, such as on a timeout, a server error or a bad API key. The reason is on stderr, and stdout is empty.
- `3`: the model ended its turn without an answer.

A turn that holds only thinking is not the end. Beast keeps the thinking, tells the model to continue, and asks up to 3 more times.

A model request fails when the model sends nothing while its turn waits for output. The first output may take an hour, which covers a long prefill; `requestTimeoutSeconds` in the model's settings changes that. Once output has begun, the limit is 600 s. Tool calls and subagents do not count: each tool call has its own timeout.

For benchmarks, `beast --stats -p "..."` ends stderr with one line, whatever the exit code. A run that fails part way, such as on a provider's 529 or 400, reports the work done before it stopped; a run that fails before the agent starts reports zeros. Without `--stats` no such line is written:

```
[stats] {"tool_calls": 1234, "output_tokens": 4567890, "seconds": 7380.4}
```

The totals cover every conversation, subagents included. Output tokens are the counts the providers report, including replies Beast discarded and retried. Seconds run from Beast's start to its exit.

`--seed <n>` makes every conversation of the run, subagents included, sample under seed `n`, ahead of any seed a model has in its settings. Only Chat Completions endpoints take a seed; the Messages and Responses APIs have none, so a conversation on one of those is not seeded. A seed makes a server repeat itself only when the whole request matches, so a long run can still diverge.

---

## Repeatable runs

If a run repeats exactly, you can change one thing, a prompt, a tool, a model setting, and know that any difference came from that change. That takes more than a seed, because one differing byte in any tool result sends the rest of the run somewhere else. So in a seeded run, Beast also:

- counts time instead of reading the clock, so file times and anything a script asks the clock for come out the same
- makes `browser_screenshot` run a page for an exact number of timesteps and give the same bytes every time
- gives shell output that varies from run to run a fixed form, or removes it: HTTP dates and per-request headers, `ls -l` dates, and graphics context addresses
- tells the model what has to stay the same on every run
- makes `fetch_url` purely mechanical: what it returns depends only on what was downloaded
- adds one to the seed for each model reply already in the conversation, so no two turns share their random draws. One seed on every request made a copied turn come out the same again and again, and the run looped

---

## Config files

Configs live in **`~/.beast/`**

A project can have its own `/project/.beast/roles.json` to override system prompts for that repo. Your API keys are entered once only, and stay in your home folder.

**Local models:** If you run your LLM on the host machine or in another Docker container, remember the agent is in Docker, so it reaches the host at `host.docker.internal`, not `localhost`. `/config` fixes this for you automatically if you get it wrong.

---

## Security model

The Beast agent program runs as root inside the container, but everything the LLM runs inside it are not.  This is nice because it means folders mounted for the agent, like the API keys and the `~/.beast/` folder where logs are stored, cannot be read or modified by the model.  It cannot steal your keys, cover its tracks, or hack your githooks to backdoor your host machine and elevate access.  All host commands are gated and can be as loose or locked down as you want.  

Sometimes a task requires packages installed that aren't built into the container, so `apt_install` is provided that allows plainly named packages to be installed.  pip, npm, cargo, and go install into `/home/beast/` which is the unprivileged user inside the container.  This all goes away when the session is deleted.

Basically, the model is allowed to modify the environment as it needs, but mainly sticks to `/workspace/` and `/tmp/`.

Finally, any top-level dot-folders are read only to the model.  This means `.git`, `.github`, `.vscode`, `.venv`, including any new ones it creates, are not writeable.  This prevents attacks on CI and editor configs.  Any edits to that would have to go through a `host_command` instead, which is actively monitored.

THIS IS NOT A SUBSTITUTE FOR DILIGENCE.  Beast makes a best effort at protecting the user, but these are essentially rogue alien programming agents invited into your computer with the hope they are well behaved.  I cannot be held responsible for the outputs of any LLM.  If you don't agree with that, you may not use this software.

---

MIT License
