# Pluriox

Run several Roblox clients on one Windows PC, each logged into a different account, and play them all at the same time.

## How it works

- **Multiple clients:** Roblox allows only one client by holding a named Windows lock (`ROBLOX_singletonMutex`). Pluriox grabs that lock first, so every client can open. Nothing is injected into Roblox and no Roblox files are changed.
- **Different accounts:** each account lives in its own browser profile (Chrome, Edge or Brave). You log in there once, the normal way. When you press **Play**, Pluriox opens that profile at your game, and Roblox starts as that account. Pluriox never sees or stores passwords or cookies.
- **Teleport fix (error 773):** when several clients share Roblox's login file they overwrite each other, which breaks teleports. With this on, Pluriox holds that file open so clients can't touch it. It never reads the file.

## Use it

1. **Close Roblox completely** (or press *Close Roblox & enable* in Pluriox).
2. Start **Pluriox**. The badge should say **Multi-instance ON**. Keep Pluriox open while you play.
3. Under **Accounts**, type a name (e.g. `Main`), pick a browser, leave profile on **(new profile)**, press **Add account**. Repeat for each account.
4. Paste your game link or place ID into **Game**.
5. Press **Play** on an account.
   - **First time only:** the new browser profile opens roblox.com. Log in to that account, then open the game and press Play there. Tick *Always allow* on the "Open Roblox?" prompt.
   - After that, **Play** joins the game directly as that account.
6. Press **Play** on the next account, and so on.
7. **Tile windows** arranges all clients in a grid.

Pluriox opens each account in a browser profile, so the Roblox desktop app's own login isn't used. Launch every account, your main one included, from Pluriox.

### If a client asks you to log in

Roblox changed how its website launches games. The old `games/start?placeId=` link (which Pluriox used at first) now opens Roblox through its `roblox://` app link, which carries no sign-in, so the client shows the login page. The green **Play** button on the game page still launches the client signed in. So Pluriox opens each account on the game page and you press **Play** once per account; Quick Launch opens the host's profile and you press **Join**.

### Recommended maximum is a suggestion, not a limit

The Performance tab shows how many clients your PC can comfortably run. Launch all and Quick Launch will **warn** when you go past it but **won't stop** — you can run as many as you like.

## Build

Requires the .NET 10 SDK.

```powershell
dotnet build Pluriox\Pluriox.csproj -c Release
```

The app is `Pluriox\bin\Release\net10.0-windows\Pluriox.exe`. Settings are saved in `%APPDATA%\Pluriox\settings.json` (account names and browser profile names only).

## Features

- **Home** — launch all accounts in order (main first), Quick Launch (host joins, others follow it into the same server as friends), one-click Optimize, live clients list with CPU/RAM, and window arrangement (grid, main + sidebar, side by side, stacked) on any screen.
- **Accounts** — add accounts (one browser profile each), star your main account, delete a Pluriox-made profile when removing an account.
- **Performance** — your PC's specs, a smart recommended maximum number of clients (computed live from free RAM, CPU threads and VRAM), optimization profiles (Off / Balanced / Max savings / Custom) and Advanced options: FPS cap, lowest graphics, CPU priority, Windows efficiency mode, memory trimming, mute alts, keep alts off half the CPU.
- **AFK mode** — keeps alts in the game past Roblox's 20-minute idle kick with a low-distraction nudge: it waits until you pause, sends one brief input to each alt, and puts your window and cursor straight back. Your main account is left alone by default.

### How the optimizations work (no cheating involved)

- **FPS cap and graphics** are written into Roblox's own `GlobalBasicSettings_13.xml` before an alt launches — the same file Roblox writes from its in-game settings menu. (The old FastFlag FPS unlock is ignored by Roblox since its 2025 flag allowlist, so this is the supported way.) These apply to clients started after the change.
- **Priority, efficiency mode, CPU affinity, memory trimming and mute** use standard Windows APIs on the client process. They apply instantly and are reverted when optimization is turned off.
- Your **main (★) account is never optimized, muted or nudged** — it keeps full quality.

## Limits

- Roblox doesn't officially support several clients on one PC. A Roblox update can break this at any time.
- Each client uses a lot of RAM and CPU. Your PC decides how many you can run.
- Roblox kicks players who are idle for 20 minutes. Pluriox doesn't fake input.
- Individual games may have their own rules about alt accounts and AFK farming — check before using AFK mode in a game.
- Quick Launch's "follow the host" step relies on the accounts being friends with the host and reads the host's user ID from Roblox's own log; if the host can't be confirmed in-game (e.g. still logging in), it stops and tells you.
