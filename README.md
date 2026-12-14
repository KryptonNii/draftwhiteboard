# DraftWhiteboard

A plain white, infinite sheet of scratch paper for Windows laptops with a touchscreen and an active pen (MPP / Windows Ink, such as the ASUS Pen). Open it and write. There is no sign-in, cloud sync, stickers, or text boxes.

Built with C# and WPF. MIT licensed.

## Features

- **Pressure-sensitive ink.** Stroke width follows pen pressure, with natural tapering at the start and end of each stroke. Ink under the pen tip is drawn on a dedicated real-time thread, so it does not wait for the UI thread.
- **Draw and hold.** Draw a triangle, square, rectangle, circle, ellipse or straight line in one stroke. Hold the pen tip or left mouse button still for two seconds to straighten it. Close the outline for a closed shape. Lift early to keep the freehand stroke. A recognized shape is one ordinary, undoable ink stroke.
- **Paste and annotate pictures.** Copy a screenshot, photo or image file, then press `Ctrl+V` or use the clipboard button. Drag the selected picture to move it. Drag a corner, pinch, or use the size buttons to scale it proportionally. Choose **完成** or press `Esc` to write on top. Ink stays in place when you move a picture.
- **Pen and finger are kept separate.** Only the pen writes. One finger pans, two fingers pinch to zoom. Palm and finger touches are ignored while the pen is near the screen.
- **Infinite canvas.** Pure white, with no edges in any direction. Only content near the viewport is rendered, so a page with tens of thousands of strokes still scrolls.
- **Both pen side buttons are used.** Hold the front button (eraser) to erase whole strokes; release it and you are writing again. Hold the rear button (barrel) to draw a lasso, then drag the selected ink to move it.
- **Pages and files.** Flip between pages and add new ones in the bottom-right corner. Create, switch, and delete files in the top-left corner. Each page remembers its own zoom and position.
- **A small floating toolbar.** Six preset colors plus a custom color picker, three pen sizes, eraser, lasso, undo and redo. The toolbar fades while you write.
- **Local auto-save.** The app saves ink and pictures with each page. You can delete the original image file after pasting.

## Install

Download `DraftWhiteboard-x.y.z-win-x64.msi` from [Releases](../../releases) and run it. It installs to `Program Files\DraftWhiteboard` and adds a Start menu shortcut. Administrator rights are required.

The .NET runtime is bundled, so nothing else needs to be installed. Requires 64-bit Windows 10 or 11.

The installer is not code-signed, so Windows SmartScreen may warn about an unknown publisher.

## Controls

| Input | Action |
| --- | --- |
| Pen tip | Write |
| Hold the tip or left mouse button down for 2 seconds at the end of a stroke | Snap a recognized shape into place |
| Front pen button (hold) or tail eraser | Erase whole strokes |
| Rear pen button (hold) | Lasso select; drag inside the selection to move it |
| Mouse click, finger tap or lasso tap on a picture | Select the picture again |
| Drag on a selected picture | Move the picture with a pen, mouse or finger |
| Drag a corner or pinch on a selected picture | Resize the picture |
| One finger | Pan, with inertia |
| Two fingers | Zoom |
| Mouse left / right / middle button | Write / erase / pan |
| Wheel, `Shift`+wheel, `Ctrl`+wheel | Scroll vertically, scroll horizontally, zoom |

| Shortcut | Action |
| --- | --- |
| `Ctrl+V` | Paste a picture at the center of the current view |
| `Ctrl+Z` / `Ctrl+Y` | Undo / redo |
| `Ctrl +` / `Ctrl -` / `Ctrl+0` | Zoom in / zoom out / reset to 100% |
| `PageUp` / `PageDown` | Previous page / next page |
| `Delete` / `Esc` | Delete the selected picture or ink / clear the selection |

The side buttons are recognized the way MPP pens normally report them: the eraser button makes Windows report the pen as inverted, and the barrel button is the pen's right-click button. If the two buttons are swapped on your pen, please open an issue.

## Where your notes are stored

Notes are saved in `%LOCALAPPDATA%\DraftWhiteboard`:

```
library.json                 file list, current file, pen color and size
files\<id>\notebook.json     page list and the viewport of each page
files\<id>\page-<id>.isf     ink of each page (Ink Serialized Format)
files\<id>\page-<id>.images\ PNG files and layout.json for each page with pictures
```

Uninstalling does not delete your notes. Set the `WHITEBOARD_DATA` environment variable to store them in a different folder.

## Build from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet run -c Release --project src\DraftWhiteboard\DraftWhiteboard.csproj
```

Or double-click `run.cmd`.

To build the MSI installer and a portable single-file exe into `artifacts\` (the WiX toolset is restored from NuGet automatically):

```powershell
.\build.ps1 -Version 1.2.0
```

## How it works

```
src\DraftWhiteboard\
  Ink\InkSurface.cs          canvas control: input routing, viewport, erasing, lasso, undo
  Ink\InkSurface.Images.cs   picture layer, selection, movement and proportional resizing
  Ink\TouchNavigation.cs     finger tracking, pinch center and release velocity
  Ink\ShapeRecognizer.cs     fitting lines, polygons, circles and ellipses
  Ink\WetInkRenderer.cs      real-time ink (DynamicRenderer, runs on the pen thread)
  Ink\StrokeTessellator.cs   midpoint quadratic Bezier fitting and pressure outline
  Ink\TileRasterizer.cs      background tile rasterizer (analytic anti-aliasing, CPU only)
  Ink\InkPage.cs             page, sparse multi-level grid index, undo stack
  Storage\                   multi-file library, clipboard images and page auto-save
  MainWindow.xaml(.cs)       toolbar, pager, file list
installer\                   WiX installer project
```

- **Input routing.** A `StylusPlugIn` checks the digitizer type. The canvas tracks touch points directly, including transitions between one finger and two. It ignores large contacts and touches that start while the pen is hovering, writing, or within 100 ms of leaving.
- **Infinite canvas.** The canvas has no size. Strokes live in a sparse multi-level grid keyed by cell coordinates (cells at level L are 512·2^L wide), and a tile only exists where something has been written.
- **Rendering.** A single transform moves the visible ink. Tile updates run at frame boundaries and prioritize the visible area over prefetching, with up to three background workers. Fresh strokes appear as vector overlays. At high zoom, sparse tiles use vectors and dense tiles use resolution-limited bitmaps.
- **Saving.** The UI thread only takes a snapshot. Serialization and disk writes happen on a background thread, using a temporary file followed by an atomic replace.

## Tests

The checks run in a temporary notebook. The optional `--soak` pass repeats touch panning at four zoom levels with 30,000 strokes.

```powershell
dotnet run -c Release --project tests\DraftWhiteboard.Tests -- --soak
```

The app's `--stress N --bench` switches **write random ink to the current notebook** and report pan timings in `bench.txt`. Set `WHITEBOARD_DATA` to an empty test folder before running the benchmark.

## Known limitations

- A dense area can look softer at very high zoom. During rapid movement, newly exposed tiles can take a moment to fill in.
- Stacking order between strokes in neighboring tiles is approximate.
- Single pages cannot be deleted and files cannot be renamed yet. Ink selections support moving and deleting only.
- Paste imports one image at a time. Very large photos are reduced to fit within 16 megapixels and 8,192 pixels per side.

## License

[MIT](LICENSE)
