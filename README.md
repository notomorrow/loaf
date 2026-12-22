# Loaf

A desktop front end for [Crumb](../crumb): your workspaces, what is opened in each, the stream's history, and who
holds which lock. It is laid out as P4V is: the file trees on the left, a Workspace tab for the files on this machine
and a Depot tab for the stream as the server has it, and Changes, History, Team and Shelves in the middle. A panel on
the right shows the file you pick, and takes no room until you do. It is fast, it is warm to look at, and it follows changes
made outside it the moment they land, so a person or an agent running `crumb` in a terminal shows up live.

```
 Loaf (C#, Avalonia 11, .NET 10)                     loafcore (C++23)                   crumbd
 +----------------------------------+   C API,       +--------------------------+   TCP 2786
 | views, MVVM, GPU drawn by Skia   |   JSON in/out  | one worker per session,  | <-----------> server
 | file system watchers             | <------------> | Crumb.Client operations, |
 +----------------------------------+   5 functions  | Crumb.Cli's log lines    |
                                                     +--------------------------+
```

- **`Core/`** builds `loafcore.dll`, or `libloafcore.dylib` on a Mac, from Crumb's own sources, with Crumb's flags and
  vcpkg manifest. Every action calls the same `Crumb.Client` operation the matching `crumb` command calls, and the
  activity log shows the lines that command would print. Loaf never builds a wire message. The API is in
  [LoafCore.h](Core/Include/LoafCore.h).
- **`App/`** is the Avalonia app. It never blocks on the network: requests run on the worker of their session, one
  per server and one per workspace, and come back as events.
- **`Diff/`** is the diff and the three-way merge, plain C# with no UI in it. `App/Compare/` has their windows.

## Build and run

Needs Visual Studio 2026 with the C++ workload, or on a Mac macOS 26, Xcode 26, Ninja and PowerShell 7
(`brew install ninja powershell`). Both need CMake 3.30+, `VCPKG_ROOT` set, the .NET 10 SDK, and a Crumb checkout beside
this folder (`../crumb`, or set `LOAF_CRUMB_ROOT`) whose Crumb.Client has `ListStreamFiles`, which the Depot tree is
built on, `SyncOptions::bAllowMassDelete`, which a sync the person confirmed passes, the `MoveSource` and `MoveTarget`
that status sets on files moved outside Crumb, which the Changes tab's Moved on disk group shows,
`HaveList::HasFiles`, which tells the file watcher whether a change in an ignored folder matters, and
`Crumb/Client/Shelves.hpp`, for shelving.

```powershell
./build.ps1 -Run
```

`-Config Debug|Development|Shipping` picks loafcore's build, `-Publish` makes `Build/Publish/`, which has .NET inside it
and runs where none is installed, and `-Tools` also builds `crumb` and `crumbd` from the same sources.

### Tests

```powershell
./build.ps1 -Tools
dotnet test Tests/Diff -c Release
dotnet test Tests/Ui -c Release
```

`Tests/Diff` checks the diff and the merge, partly against `git merge-file` on made-up files; `LOAF_FUZZ=300` tries
more of them. `Tests/Ui` runs the real windows offscreen, with keys and clicks, and against a `crumbd` of its own when
`-Tools` has built one. `LOAF_SHOTS=<folder>` keeps pictures of the windows.

## Releases and updates

[.github/workflows/build.yml](.github/workflows/build.yml) builds and tests loafcore and the app on Windows and macOS on
every push to `main` and every pull request, and keeps the installers on the run. Pushing a tag publishes a release once
both are built:

```powershell
git tag v0.2.0
git push origin v0.2.0
```

The release has an installer for each system, neither of which needs .NET installed, and the packages installed copies
update from, including a small delta from the release before:

- **Windows:** `Loaf-win-Setup.exe` installs Loaf for the current user, with no administrator.
- **macOS 26 or later, Apple silicon:** `Loaf-osx-Setup.pkg` installs `Loaf.app` in Applications.
  `Loaf-osx-Portable.zip` has the app alone, to put there by hand. macOS stops either the first time, since Apple
  doesn't know who made it: open it once, then choose **Open Anyway** in System Settings, Privacy & Security.

An installed Loaf looks for a newer release a few seconds after it opens and every four hours, downloads it in the
background, and offers **Restart for Loaf x.y.z** in the status bar. Left alone, the update is put in place the next
time Loaf opens. The palette has **Check for updates**. A copy run from a build folder never updates itself.

[Scripts/Pack.ps1](Scripts/Pack.ps1) is what the workflow runs, with [Velopack](https://velopack.io) doing the packing:
`./Scripts/Pack.ps1 -Version 0.2.0` makes the same files in `Build/Releases`, for the system it runs on. Its help shows
how to try an update against a local folder instead of GitHub.

The workflow needs a few things set up once:

- **Crumb.** CI checks out `notomorrow/crumb` at `CRUMB_REF` in the workflow, beside Loaf. Crumb is private, so give
  the workflow a read-only deploy key: run `ssh-keygen -t ed25519 -f crumb-ci -C "Loaf CI"` with no passphrase, add
  `crumb-ci.pub` to Crumb's deploy keys (Settings, Deploy keys, without write access), add the private `crumb-ci` to
  this repository's Actions secrets as `CRUMB_DEPLOY_KEY`, then delete both files. Move `CRUMB_REF` forward when Loaf
  needs newer Crumb.Client.
- **Where updates come from.** Installed copies read the releases of `LoafUpdateFeed` in
  [Loaf.csproj](App/Loaf.csproj), this repository. While it is private, GitHub only shows its releases to someone
  signed in, so an installed Loaf needs a token that can read it in `LOAF_UPDATE_TOKEN`. `LOAF_UPDATE_FEED` points one
  copy at another repository, a URL or a folder.
- **Signing.** Releases aren't signed, so Windows SmartScreen warns on the first run of the setup, and macOS stops the
  first run as above. Once there are certificates, `vpk pack` takes `--signParams` or `--azureTrustedSignFile` on
  Windows, and `--signAppIdentity`, `--signInstallIdentity` and `--notaryProfile` on a Mac.

## Try it

```powershell
./build.ps1 -Tools
./Scripts/Demo.ps1
```

The demo makes a `crumbd` on `localhost:27861` with a `//Game` depot, two people (ada and bob) with some history, and
work in progress: an edit, an add, a lock in a numbered change, a hijacked file, a new file and a shelf of bob's. It
lives under `Build/Demo` and uses its own `CRUMB_CONFIG_FOLDER`, so your real Crumb credentials are never touched. `-Reset`
starts over.

## Looking at files

- **Click a file or folder** in either tree to see its history. A renamed file's goes back past the rename. The arrow
  beside a folder, or a double click, opens it; the arrow keys walk the tree, and the History tab follows while it shows.
- **A file in Changes, History or Shelves** opens its diff in the right-hand panel, and is selected in the file tree on the
  left, so you can see where it lives.
- **A file in the Workspace or Depot tree** opens whole: the Workspace tree shows it as it is on disk, the Depot tree
  as the stream's newest revision. Code and text are coloured by their language (TextMate grammars, with CDF's own in
  `App/Grammars`); PNG, JPEG, BMP, GIF, WebP and TGA show as pictures; glTF models list their meshes, triangles,
  materials and animations, with the textures packed inside; WAV files draw their waveform; Ogg, FLAC, DDS and
  Photoshop files say what they hold; anything else shows as hex.
- The panel resizes from its edge, closes with Esc or its ✕, and pops out into a window of its own for a second
  screen. **Open** hands the file to its app; a depot revision goes as a copy under your temp folder.

Double-click a file, or press Ctrl+D, to compare it in a window of its own. A file that needs resolve opens in the
merge window instead.

The servers sidebar is hidden to give the lists the room. The back arrow beside a workspace's name, or Alt+Home, goes
to the start screen, which lists every server and its workspaces; Ctrl+Shift+B brings the sidebar back.

History lists what the server has. **Greyed changes** are the ones your workspace doesn't have yet, which Get latest
brings in; after syncing only some files, a change stays grey until all of its files are here.

## Shelving

A shelf keeps a pending change's files on the server without submitting them: to set work aside, to move it to another
machine, or to hand it to someone.

- **Shelve** in the Changes tab stores the selected files as they are, and you keep working on them. **Shelve and
  revert** puts them back as they were too, so the shelf has the only copy. A change's **…** menu does either to all of
  its files. A shelf belongs to a numbered change, so files in the default change move into a new one, which Loaf asks
  you to describe. Shelving a file again replaces the copy on the shelf.
- **A change with a shelf** says how many files are on it, and a click there shows them.
- **The Shelves tab** lists everyone's shelves in the stream, each file with its diff against the revision it was opened
  from. **Unshelve** opens a shelf's files in a pending change of yours, whoever shelved them; right-click files to
  unshelve only those. **Submit** and **Delete** are there for your own shelves. Submitting one leaves your workspace's
  files alone.

Loaf asks before a shelf costs you anything. Unshelving over files that changed on disk without being opened would
replace them. For files you have open, it says which you will merge with the shelf's copy, in the merge window as after
a sync, and which would be replaced. Submitting a pending change deletes its shelf, so Loaf names the files that are only
there.

## Comparing and merging

**The diff window** shows two versions side by side or as one (**Split** and **Unified**, Ctrl+\\), with the changed
words marked in each line. The version on this machine can be edited right there. An arrow beside each change puts the
old lines back, and Ctrl+S saves.

**The merge window** has yours on the left, theirs on the right and the result between them. The result is an editor:
type in it wherever you like. A line's colour says where it came from:

| Colour | Is |
| --- | --- |
| Red | A conflict, still open |
| Blue | From yours |
| Purple | From theirs |
| Teal | The same change on both sides |
| Amber | Merged word by word, to check |
| Grey | Typed by hand |

Each change has a tick beside it, on its own side. Tick yours, theirs or both, and untick to leave one out. **Unified**
shows the result alone, with open conflicts between markers and buttons on each. **Base** adds the version both sides
started from.

What the merge does by itself:

- Changes to different lines go in, also when they touch. A line both sides added at one place goes in once.
- Where both sides changed the same lines but different words, both go in, and the result is marked to check.
- Anything else is a conflict, cut down to the lines that really differ.
- Undo goes back over choices as well as typing. Lines typed beside a conflict leave it open.
- Line endings, the byte order mark, the last line break and bytes that aren't UTF-8 stay as they are.
- A merge with open conflicts can only be saved with markers around them, and Loaf says so first.

| Keys | In both windows |
| --- | --- |
| F8, Shift F8 | Next and previous change; in a merge, conflict |
| Alt Down, Alt Up | Next and previous change of any kind |
| Ctrl \\ | Split or unified |
| Shift Alt and the arrows | Pick a column, to type on several lines at once |
| Shift Alt click, Alt drag | The same with the mouse, from the caret to the click or over what is dragged |
| Ctrl F | Find |
| Ctrl S | Save |
| Esc | Close |

| Keys | In the merge window |
| --- | --- |
| Alt 1, Alt 2 | Yours, theirs |
| Alt 3, Alt 4 | Both, yours first or theirs first |
| Alt 5 | Both, merged by word |
| Alt 0 | Neither: the lines as they were |
| Alt Enter | Looks right, go to the next one |
| Ctrl B | Show the base |

On a Mac, Cmd does what Ctrl does in both windows, and a column is picked with Shift Ctrl and the arrows or a click, or
with a Ctrl drag.

### From other programs

An installed Loaf is `%LOCALAPPDATA%\Loaf\current\Loaf.exe`, or `/Applications/Loaf.app/Contents/MacOS/Loaf` on a Mac.

```
Loaf diff <left> <right>                    compare two files; edits to the right one can be saved
Loaf diff <file>                            compare a workspace file with the revision it came from
Loaf merge <base> <theirs> <yours> <out>    merge, and write the result to <out>
Loaf resolve <file>                         merge a workspace file that needs resolve, and record it
```

`merge` and `resolve` exit with 0 when the file is merged, 1 when the window was closed or conflict markers were left
in, and 2 when something went wrong. `merge --auto` opens no window when nothing needs a look. `Loaf --help` has the
other options.

- **crumb:** `crumb resolve -Tool -MergeTool "Loaf merge {Base} {Theirs} {Yours} {Out}"`
- **beans and Chimera** look for Loaf in `LOAF_EXE`, then where it installs, then on the `PATH`.
- **git**, in `~/.gitconfig`:

```ini
[merge]
	tool = loaf
[mergetool "loaf"]
	cmd = \"$LOCALAPPDATA/Loaf/current/Loaf.exe\" merge \"$BASE\" \"$REMOTE\" \"$LOCAL\" \"$MERGED\" --name \"$MERGED\" --auto
	trustExitCode = true
[diff]
	tool = loaf
[difftool "loaf"]
	cmd = \"$LOCALAPPDATA/Loaf/current/Loaf.exe\" diff \"$LOCAL\" \"$REMOTE\" --name \"$MERGED\"
```

## Live updates

Loaf watches every workspace it knows. Every crumb command that changes local state writes `.crumb/State.db`, and the
working tree of an open workspace is watched for edits, adds, deletes and read-only flips. A burst of changes is
gathered for 150 ms (at most 900 ms while it keeps coming) and then refreshes only what it can have changed, with a
local status that writes nothing, so a refresh never sets off another. A refresh that finds nothing new leaves the
screen alone. When one workspace's state changes, the other open workspaces on the same stream refresh their history,
team and shelves views, which is how a submit made in another workspace on this machine appears at once.

Crumb has no change feed yet for what is submitted on other machines, so the workspace on screen asks for the newest
change every 20 seconds and when the window regains focus, and reads the history again when there is a new one. Who has
what open follows on focus, after any operation, and on F5, and so do shelves, which the Shelves tab also checks for
every 20 seconds while it shows.

History, file contents and the depot listing each have a connection of their own, so a click never waits for a scan or a
sync, and one that another click has overtaken is given up. While files keep changing, as in a build, the next
scan waits three times as long as the last one took, up to 5 seconds. `LOAF_SPEED=1 LOAF_DELAY=9 dotnet test Tests/Ui --filter SpeedTests` times all this in a
workspace of 3,000 files with a server 18 ms away.

## Keys

| Keys | Does |
| --- | --- |
| Ctrl K, Ctrl P | Search files, changes and commands |
| F5, Ctrl R | Refresh |
| Ctrl Shift S | Sync… |
| Ctrl Enter | Submit, in the description box |
| Ctrl D | Compare the selected file, in Changes and Shelves |
| Ctrl 1, 2, 3 | Changes, History, Team |
| Ctrl 4, 5 | The Workspace tree, the Depot tree |
| Ctrl 6 | Shelves |
| Ctrl B | Show or hide the file trees |
| Esc | Close the right-hand panel |
| Alt Home | All workspaces, the start screen |
| Ctrl Shift B | Show or hide the servers sidebar |
| Ctrl Shift L | Light or dark theme |
| Ctrl ` | Activity log |

The palette also has **Check for updates**, and **Restart for Loaf x.y.z** once one is downloaded.

Drop a workspace folder on the window to open it.
