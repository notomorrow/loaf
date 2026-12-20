# Loaf

A desktop front end for [Crumb](../crumb): your workspaces, what is opened in each, the stream's history, and who
holds which lock. It is laid out as P4V is: the file trees on the left, a Workspace tab for the files on this machine
and a Depot tab for the stream as the server has it, and Changes, History and Team on the right. It is fast, it is warm
to look at, and it follows changes made outside it the moment they land, so a person or an agent running `crumb` in a
terminal shows up live.

```
 Loaf (C#, Avalonia 11, .NET 10)                     loafcore.dll (C++23)               crumbd
 +----------------------------------+   C API,       +--------------------------+   TCP 2786
 | views, MVVM, GPU drawn by Skia   |   JSON in/out  | one worker per session,  | <-----------> server
 | file system watchers             | <------------> | Crumb.Client operations, |
 +----------------------------------+   5 functions  | Crumb.Cli's log lines    |
                                                     +--------------------------+
```

- **`Core/`** builds `loafcore.dll` from Crumb's own sources, with Crumb's flags and vcpkg manifest. Every action calls
  the same `Crumb.Client` operation the matching `crumb` command calls, and the activity log shows the lines that
  command would print. Loaf never builds a wire message. The API is in [LoafCore.h](Core/Include/LoafCore.h).
- **`App/`** is the Avalonia app. It never blocks on the network: requests run on the worker of their session, one
  per server and one per workspace, and come back as events.

## Build and run

Needs Visual Studio 2026 with the C++ workload, CMake 3.30+, `VCPKG_ROOT` set, the .NET 10 SDK, and a Crumb checkout
beside this folder (`../crumb`, or set `LOAF_CRUMB_ROOT`) whose Crumb.Client has `ListStreamFiles`, which the Depot
tree is built on.

```powershell
./build.ps1 -Run
```

`-Config Debug|Development|Shipping` picks loafcore's build, `-Publish` makes a self-contained `Build/Publish/`, and
`-Tools` also builds `crumb.exe` and `crumbd.exe` from the same sources.

## Try it

```powershell
./build.ps1 -Tools
./Scripts/Demo.ps1
```

The demo makes a `crumbd` on `localhost:27861` with a `//Game` depot, two people (ada and bob) with some history, and
work in progress: an edit, an add, a lock in a numbered change, a hijacked file and a new file. It lives under
`Build/Demo` and uses its own `CRUMB_CONFIG_FOLDER`, so your real Crumb credentials are never touched. `-Reset`
starts over.

## Live updates

Loaf watches every workspace it knows. Every crumb command that changes local state writes `.crumb/State.db`, and the
working tree of an open workspace is watched for edits, adds, deletes and read-only flips. A burst of changes is
gathered for 150 ms (at most 900 ms while it keeps coming) and then refreshes only what it can have changed, with a
local status that writes nothing, so a refresh never sets off another. A refresh that finds nothing new leaves the
screen alone. When one workspace's state changes, the other open workspaces on the same stream refresh their history
and team views, which is how a submit made in another workspace on this machine appears at once.

Changes made on other machines arrive when the window regains focus, after any operation, and on F5. Crumb has no
change feed yet for pushing them sooner.

## Keys

| Keys | Does |
| --- | --- |
| Ctrl K, Ctrl P | Search files, changes and commands |
| F5, Ctrl R | Refresh |
| Ctrl Shift S | Sync… |
| Ctrl Enter | Submit, in the description box |
| Ctrl 1, 2, 3 | Changes, History, Team |
| Ctrl 4, 5 | The Workspace tree, the Depot tree |
| Ctrl B | Show or hide the file trees |
| Ctrl Shift L | Light or dark theme |
| Ctrl ` | Activity log |

Drop a workspace folder on the window to open it.
