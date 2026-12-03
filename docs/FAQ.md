# Interface Sync: help and questions

## How does it work?

Interface Sync copies your World of Warcraft `WTF\Account` folder (keybindings, macros and addon settings) to a
folder called `InterfaceSync` in your own cloud folder (Google Drive, OneDrive, Dropbox or iCloud Drive), and from
there to your other computers. Your cloud app does the uploading; Interface Sync never connects to it directly.

- It syncs **only while the game is closed**: when you quit, it uploads what changed; when another computer
  uploaded something newer, it downloads it before you next play.
- Every file it replaces is **backed up first** (the newest 5 backups per game version are kept).
- It never touches your game files, your addons or `Config.wtf` (graphics and sound, which differ per computer).

## The one rule

**Quit the game on one computer before playing on another.** If you play on two computers at once, both change the
same settings and Interface Sync can't merge them; it then asks you which copy to keep (the other is kept as a
backup).

## Can I shut down right after quitting the game?

Yes. Your settings are uploaded a few seconds after the game closes; the Interface Sync menu by the clock says
"Uploading your settings: don't shut down yet" until then, and "In sync: safe to shut down" after. On Windows, if
you shut down sooner, Windows waits while Interface Sync finishes (you'll see "Uploading your WoW settings…" on the
"closing apps" screen for a moment); on a Mac, logging out or shutting down waits the same way.

Your cloud app (Google Drive, OneDrive, Dropbox, iCloud Drive) then sends the files to the internet, which usually
takes a few seconds more. If the computer turns off before it does, it finishes the next time the computer starts,
so start that computer once before playing on another one.

## "Settings changed in two places"

Both computers changed the settings since they last synced. Open Interface Sync, click **Choose which to keep**,
and pick the copy you want. The newer one is suggested. The other copy is saved as a backup, so nothing is lost.

## How do I undo a sync, or a game update that reset my settings?

Open **Backups** in the sidebar (or click **Backups** on the game version's tile). Click **Restore** next to a backup
or snapshot. It happens at once, and **Undo** in the note that appears puts things back exactly. Your current settings
are backed up first, and the restored ones are uploaded to your other computers.

When the game is updated, Interface Sync saves a copy of your settings first ("Before game update …").

## What is a snapshot?

A copy of your settings you save yourself, with a name, from **Backups**: type a name and click **Save snapshot**. Snapshots are kept
until you delete them.

## Settings of addons I removed

Settings of an addon you've uninstalled (its folder is gone from `Interface\AddOns`) are left out on that computer:
they aren't downloaded or uploaded there, and your other computers keep syncing theirs. Install the addon again and
its settings come back (the newest copy wins). Blizzard's own settings and keybindings, macros and other
account-wide files always sync. In **Choose what syncs** you can switch this off per game version, and **Clean up**
removes the leftover settings on this computer to make backups smaller; a backup is made first, so it can be undone,
and the cloud copies are never touched. If the AddOns folder can't be read, nothing is left out.

## My cloud app keeps files "online only"

Interface Sync needs the files on your computer. Make the `InterfaceSync` folder available offline:

- **OneDrive:** right-click the folder → **Always keep on this device**.
- **iCloud Drive (Mac):** right-click → **Keep Downloaded**.
- **Dropbox:** right-click → **Make available offline**.
- **Google Drive:** right-click → **Offline access → Available offline**, or use "Mirror files".

## It found a copy of the InterfaceSync folder

Cloud apps sometimes make a copy ("InterfaceSync (1)") when two computers save at the same moment. Interface Sync
only uses the original and never deletes anything in your cloud folder. Look inside the copy, and delete it in your
cloud app when you're sure you don't need it.

## Windows says it doesn't recognise the app / macOS won't open it

The app isn't code-signed yet. On Windows, click **More info → Run anyway**. On a Mac, open System Settings →
Privacy & Security and click **Open Anyway**. See the "How to open" guide that comes with the download.

## How do I report a problem?

Open Interface Sync → **Settings** → **Advanced** → **Report a problem**. It opens a new GitHub issue with the diagnostics
filled in (folder names only, no personal paths). Check it, describe what happened, and click Submit.

## How do I uninstall it?

- **Windows:** Settings → Apps → Interface Sync → Uninstall. You can choose to also remove its backups and settings.
- **Mac:** click its menu-bar icon, click **Quit Interface Sync**, then drag it from Applications to the Bin.

Your cloud folder is never touched by uninstalling.
