<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/logo-dark.png">
  <img src="images/logo-light.png" alt="Rhinder: live link from Rhino to Blender" width="420">
</picture>

# Rhinder

A live link from **Rhino 9** to **Blender**, made for architectural rendering. Model in Rhino and watch Blender follow, or switch to Manual and update when you choose.

<a href="https://github.com/tokiarch/rhinder/releases/download/v1.3.1/RhinderSetup.exe"><img src="images/download.png" alt="Download Rhinder for Windows" width="340"></a>

> **Beta.** Tested on one Windows 11 PC with Rhino 9 and Blender 5.3. Please report problems under Issues.

![A demo tower modelled in Rhino, shown live in Blender with the Rhinder panel](images/panel.png)

## What it does

- **Live or Manual.** Live follows every change. Manual collects your changes and sends them when you press **Update Now**.
- **Sends only what changed**, over a connection that stays on your computer. It never edits your Rhino file.
- **Surfaces, solids, extrusions, SubD, meshes and blocks**, with layers as collections.
- **Materials:** colour, roughness, metal, transparency, glow, the base colour picture, and materials on single faces.
- **Rhino's perspective camera**, with its own on/off switch.
- **Deleted and hidden objects** disappear in Blender too.
- **Your Blender work is kept:** modifiers, swapped materials, and objects you add or copy.
- **Large models:** a layer with more than 1,000 objects arrives as a few merged pieces, and you can leave out layers you do not need.

## Install

You need Windows, Rhino 9, and Blender 4.2 or newer.

1. Download [RhinderSetup.exe](https://github.com/tokiarch/rhinder/releases/download/v1.3.1/RhinderSetup.exe).
2. Close Rhino and Blender, then open the file and click **Install**. It needs no administrator rights.

Windows may show "Windows protected your PC", because the installer is not signed with a paid certificate. If you downloaded it from this page and want to go on, choose **More info > Run anyway**. The installer's source is in the [installer](installer) folder.

### Install by hand

Download the `.yak` and `.zip` files from [Releases](https://github.com/tokiarch/rhinder/releases).

1. **Rhino:** close Rhino, then run this in PowerShell, with the folder that holds the `.yak` file:

       & "C:\Program Files\Rhino 9\System\Yak.exe" install rhinder --source "C:\path\to\folder"

2. **Blender:** go to **Edit > Preferences > Get Extensions**, open the menu at the top right, choose **Install from Disk** and pick `rhinder-blender-1.3.1.zip`.

To remove them, run `Yak.exe uninstall rhinder` with Rhino closed, and uninstall Rhinder in Blender's preferences.

## Use

1. In Rhino, type `RhinderPanel` to show the Rhinder panel. The first time after installing, Rhino may need a moment before it knows the command. If it says "Unknown command", wait a few seconds and try again.
2. Click **Open Blender**. It turns the link on, starts Blender and connects it.
3. Model in Rhino. In Blender, press **Numpad 0** to look through Rhino's camera.

**Blender already open?** Turn the link on in Rhino. Then, in Blender, press **N** in the 3D view, open the **Rhinder** tab and click **Connect**.

If only Rhino restarts, Blender reconnects by itself once you turn the link on again. If you have several Blender versions, the button starts the newest one that has Rhinder.

![The Rhinder panel in Rhino](images/rhino-panel.png)

| Rhino command | What it does |
|---|---|
| `RhinderPanel` | Shows the Rhinder panel |
| `RhinderOpenBlender` | Turns the link on, then starts and connects Blender |
| `Rhinder` | Turns the link on or off |
| `RhinderMode` | Switches between Live and Manual |
| `RhinderUpdate` | Sends waiting changes in Manual mode |
| `RhinderSkip` | Chooses layers to leave out of Blender |
| `RhinderStatus` | Shows what the link is doing |

## Limits

- **One way.** Changes in Blender do not go back to Rhino. Moving or mesh-editing a linked object is overwritten when that object next changes in Rhino.
- **Not sent:** curves, points, text, dimensions, lights, clipping planes and Grasshopper previews. Bake Grasshopper geometry first.
- **Pauses** while Blender is in Edit Mode or rendering, then catches up.
- **Memory:** Blender holds its own copy of the model, so very large models need plenty of RAM. Manual mode does not change this.
- **Security:** the link listens on `127.0.0.1:47825` only. Any program on your computer could connect to it and read the open model while the link is on.

## Build

Run `build.ps1`. The top of the file lists what it needs. The results go to `dist`.

## Licence

Copyright (c) 2026 Md Toki Tazwar. GPL-3.0-or-later. See [LICENSE](LICENSE).

Built with the help of Claude, an AI model by Anthropic.

Rhinder is an independent project. It is not affiliated with or endorsed by Robert McNeel & Associates or the Blender Foundation. Rhino and Blender are trademarks of their owners.