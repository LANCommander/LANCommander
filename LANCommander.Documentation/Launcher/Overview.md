# Launcher
## Overview
The official LANCommander launcher is a desktop application for Windows and Linux. It connects to your LANCommander server, so players can browse the server's games, install them, and launch them from one place. The launcher was redesigned in 2.2.0 to put game art first. The left rail is always shown, with links to the **Library**, the **Depot**, and **Downloads**.

![Launcher Library](./_Assets/Library.jpg)

## Connecting to a Server
The first time the launcher opens, it asks which server to connect to. Enter the address in **Server Address**, for example `192.168.1.100:5000` or `lancommander.local`, and click **Connect**. If the launcher is on the same network as the server, the **Discovered Servers** list shows any servers it finds, and you can click one to select it. Click **Rescan** to search again. Servers only appear in this list if the server's discovery beacon is enabled and its broadcasts can reach you. For Docker installs, the beacon's UDP port (35891) must be published. See [Docker](/Server/Installation/docker) for details.

Next comes the **Sign In** screen. Enter your **Username** and **Password** and click **Sign In**. If the server has single sign-on providers set up, a **Sign in with** button is shown for each one. To connect to a different server, hover over the server address at the top and click **Change**.

If you don't have an account, click **Don't have an account? Register** to create one. This link only appears if the server allows registration. Accounts can also be created from the server's web UI.

After you sign in, the launcher syncs your games from the server in the background. You can install games once the sync finishes.

## Offline Mode
When the launcher starts, it gives the last server you used five seconds to respond. If the server doesn't respond and you have stored sign-in credentials, the launcher opens your cached library in offline mode, so you can play games you already have installed. If you don't have stored credentials, the **Sign In** screen opens with the server marked offline, and you can pick a different server from there.

While offline, an **Offline Mode** badge is shown in the title bar. The launcher reconnects on its own when the server responds again, or you can click the badge or choose **Go Online** from the profile menu. To go offline yourself, choose **Switch to Offline Mode** from the profile menu.

Downloads, syncing, chat, profile changes, and packaging all need a connection to the server.

## Library
The library lists the games you've added. Your recently played games and your collections are shown as carousels, followed by all of your games. Every game in your library is also listed in the left rail, and games that aren't installed are dimmed. Click a game to open its details. Right-click it (or press **Y** on a controller) for a menu of actions, such as **Play**, **Manage**, **Browse Files**, **Verify Files**, and **Uninstall**.

### Adding a Game to Steam
Right-click an installed game and choose **Add to Steam** to put it in your Steam library as a non-Steam game, with its cover, background, logo, and icon. It's added to the Steam account that last signed in on the computer. Steam has to be closed while its library is changed, so if it's running, the launcher asks before restarting it.

Playing the game from Steam starts it through the launcher, so your saves and play time are still kept. Choose **Add to Steam** again to update the shortcut after the game's artwork changes or the launcher moves.

To do this automatically, open **Settings** and turn on **Add games to Steam when installed, and remove them when uninstalled** under **Steam**, then save. If Steam is open, changes wait until you exit it, or you can click **Update Steam Now** to restart it. Uninstalling a game also removes a shortcut you added from its menu. Games that were already installed aren't added.

### Searching and Filtering
The bar at the bottom of the library has a search box, buttons for grid, list, and horizontal views, and a filter button. Click the filter button to open **Advanced filters**, where you can:

- Sort by title or release date.
- Group by first letter, genre, or collection.
- Filter by genre, collection, tag, developer, publisher, multiplayer mode, minimum number of players, or install status.

Click the red **X** to clear all filters. Sorting by title ignores leading articles ("The", "A", "An") and case, so *The Witcher* is listed under W.

## Depot
The depot is where you browse every game available on the server, including games you haven't added to your library yet. Its home page has carousels for popular games and new releases, a search box, genre shortcuts, the server's collections, games from your library under **Your Backlog**, and multiplayer games under **Play Together**. Games already in your library are marked with a check.

![Launcher Depot](./_Assets/Depot.jpg)

![Launcher Depot Carousels](./_Assets/Depot%20Carousels.jpg)

The links under **Browse** in the left rail open the full list of titles, new releases, games to play together, or your backlog. On these pages, the **Filters** section of the rail has search, view, sort, and group options. It also has the same filters as the library, plus **In my library only**.

![Launcher Depot Filters](./_Assets/Depot%20Filters.jpg)

## Game Details
A game's page shows its art, its install status, and a button that changes with the game's state: **Install**, **Queued**, **Update**, **Play**, or **Stop** while it's running. The arrow next to the play button lists the game's other actions, such as a configuration tool. Beside it you'll find buttons to browse the game's files or open its manual, along with your play time, when you last played, and how many people are playing it now.

![Launcher Game Details](./_Assets/Game%20Details.jpg)

The page has these tabs:

- **Overview**: the game's description, tags, media, and notes.
- **Media**: every screenshot and video for the game. Click one to open it in a full-screen viewer, and use the arrows or thumbnails to move between them.
- **Issues**: known issues reported for the game and whether they're resolved. To report a new one, right-click the game and choose **Report Issue**.
- **Servers**: the game servers set up for the game, with their status and address. Click **Connect** to start the game and join that server directly.

Plugins can add tabs of their own.

The **Details** panel on the right lists the developer, publisher, genre, release date, and supported player modes. For an installed game, it also shows the installed version, the space it takes on disk, and its location. Any tools available for the game are listed under **Tools**.

![Launcher Media Lightbox](./_Assets/Media%20Lightbox.jpg)

![Launcher Game Servers](./_Assets/Servers.jpg)

![Launcher Game Issues](./_Assets/Issues.jpg)

### App Links
Games can also be started from links using the `lancommander://` scheme. `lancommander://game/{GameId}` opens the game's page, `lancommander://game/{GameId}/play` starts it, and `lancommander://game/{GameId}/join?ServerHost=...&ServerPort=...` starts it and joins a server.

## Installing Games
Click **Install** on a game to add it to your library and queue it for download. If you have more than one install location, or the game has expansions, mods, or tools, the launcher first asks where to install the game and what to include. It then shows the space available on that drive.

![Launcher Installing a Game](./_Assets/Installing.jpg)

### Changing the Install Location
By default, games are installed to a `Games` folder at the root of the drive the launcher runs from on Windows (for example `C:\Games`), and to `~/Games` on Linux. To change this, click your name in the top right, choose **Settings**, and edit **Install Directories** under **Games**. Click **Add Directory** to add more locations. If you have more than one, you'll be asked which to use each time you install a game.

To move a game that's already installed, open its **Manage** dialog and choose a new location under **Modify**.

## Managing a Game
Right-click a game and choose **Manage** to open its **Manage** dialog. Plugins can add sections of their own. The built-in sections are:

- **Options**: settings the game exposes, such as resolution or language, if the game defines any.
- **Compatibility** (Windows only): per-game [Interposer](/Interposer/Overview) settings. These include the network relay, Discord rich presence from the game, the Windows version reported to older games, a fix for DirectInput games that hang on startup, and which of your devices the game can see.
- **Modify**: change where the game is installed and which expansions, mods, and tools are installed with it.
- **Versions**: switch between the published versions of the game, and choose whether it updates automatically.
- **Saves**: manage the saves stored on the server.

![Launcher Manage Dialog](./_Assets/Manage%20-%20Modify.jpg)

![Launcher Compatibility Options](./_Assets/Manage%20-%20Compatibility.jpg)

### Versions and Updates
Server admins can publish new versions of a game. By default, installed games update automatically when a new version is published. To keep a game on its current version, clear **Automatically update this game** under **Versions**. The same list lets you switch to any other published version. Rolling back to an older version turns automatic updates off. Updates and version switches go through the download queue like any other install.

When automatic updates are off and a newer version is available, the play button reads **Update**. You can still choose **Play Without Updating** from the game's menu.

![Launcher Manage Versions](./_Assets/Manage%20-%20Versions.jpg)

### Saves
If a game has save paths configured on the server, its saves are synced automatically. The newest save on the server is downloaded before the game starts, and your save is uploaded when you stop playing. The **Saves** section lists every save stored on the server, with the newest marked **Latest**. From there you can download an older save, delete saves you no longer need, or click **Upload Current Save** to back up your progress right away.

![Launcher Manage Saves](./_Assets/Manage%20-%20Saves.jpg)

### Verifying Files
If a game isn't working properly, right-click it and choose **Verify Files**. The launcher checks the installed files against the server's copy and re-downloads any that are missing or don't match.

## Download Queue
You can queue several installs at once. Open **Downloads** from the left rail, or click the download progress at the bottom of the window, to see the queue. For each game, the queue shows overall progress, each install step as it runs, and a chart of transfer speed. It also lists what's coming up next and what has finished. Download progress is also shown on the taskbar.

![Launcher Download Queue](./_Assets/Downloads.jpg)

## Refreshing Games
The launcher syncs your games from the server each time you sign in. If games have been added or your access has changed since then, click the refresh button in the bottom left corner of the window to sync again.

## Chat
Click the chat button in the bottom right corner to open chat in its own window. You can start a conversation with one person or a group, see when someone is typing a reply, and delete conversations you no longer need. Deleting a conversation only removes it from your own list. New messages play a sound. On Windows, the taskbar button shows how many messages are unread, and it flashes when a message arrives while the launcher isn't in front.

## Seeing Who's Playing
While someone on the server is in a game, their name is highlighted in chat, and the game's page lists them under **Playing Now**. Hovering over a highlighted name (or moving to it with a controller) shows a card with the game's icon, its title, and how long they have been playing.

Games run through the LANCommander Interposer can report more, such as the map, the score, or how full the party is. The card shows these too, whether or not Discord is running. The launcher also reports what you're playing to Discord.

To choose what others see, click your name in the top right and pick an option under **Activity Status**:

- **Share what I'm playing**: the game and everything it reports. This is the default.
- **Share only the game**: the game and how long you have been playing, without the details it reports.
- **Don't share what I'm playing**: nothing. You never show as playing.

The menu offers this only while the launcher is connected to a server that supports it.

## Network Relay
If the server has the `LANCommander.Plugins.Relay` plugin installed, games can send their network traffic through the server. Players on other networks can then join LAN games as if they were on the same network, without a VPN. On Windows, turn this on with **Network Relay** in the profile menu, or choose it per game under **Compatibility** in the **Manage** dialog. Turning the relay on or off also applies to games that are already running. Only the game's own traffic goes through the relay. Relayed traffic is not encrypted. See [Interposer](/Interposer/Overview) for details and limitations.

## Profile
To change your avatar or alias, click your name in the top right and choose **Edit Profile...**. What you can change depends on the server's authentication settings.

## Big Screen Mode
Choose **Big Screen Mode** from the profile menu to switch to a fullscreen layout for TVs and handhelds. It shows battery level, a volume control, and a clock in the title bar. The launcher can also be used with a controller in either layout:

| Button | Action |
|---|---|
| A / Start | Select |
| B | Back |
| Y | Open the game's menu |
| D-pad | Move |
| LB / RB | Page up / down |

## Packaging Games
Server admins can package games directly from the launcher. Click your name in the top right and choose **Package a Game...** to start the packaging wizard. It records what an installer changes and turns the result into a game for the server. If an installer needs administrator rights, the launcher offers to restart the capture with elevated permissions and shows a desktop notification. See the [Packaging](/Packaging/Overview) documentation and the [Wizard Walkthrough](/Packaging/Wizard) for details.

![Launcher Packaging Elevation](./_Assets/Packaging%20Elevation.jpg)

## Plugins
The launcher can be extended with plugins. Open **Settings**, then click **Manage Plugins** under **Plugins** to install plugins from your LANCommander server, from a file, or from other NuGet feeds you add. Plugins the server marks as required are installed automatically. Changes to plugins take effect the next time the launcher starts.

## Updating the Launcher
The launcher checks your LANCommander server for newer versions of itself. When an update is available, an icon appears next to your name in the top right. You can also check for and start updates from **Settings** under **Updates**. If games are still installing, the launcher warns you before it updates. After an update, a **What's New** dialog shows the release notes for each new version. If the new version fails to start, the launcher rolls back to the previous one and tells you why.

## Script Debugging
Developing scripts for games is often a process of trial and error. Turn on **Enable Script Debugging** in **Settings** under **Debug**. A **Debug Scripts** button then appears on each game's page, and the option is added to the game's menu. From there you can open the **Script Debugger** or a PowerShell console for the game.

The script debugger runs a game's scripts without reinstalling it. You can set breakpoints, step through a script line by line, and inspect its variables, watch expressions, and call stack. A console shows the script's output, and you can evaluate commands while the script is stopped. Scripts can be edited and saved in the debugger, and admins can upload their changes to the server.

![Launcher Script Debugger](./_Assets/Script%20Debugger.jpg)
