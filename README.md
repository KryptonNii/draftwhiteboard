# DraftWhiteboard

A plain white, infinite sheet of scratch paper for Windows laptops with a touchscreen and an active pen (MPP / Windows Ink, such as the ASUS Pen). Open it and write. There is no sign-in, cloud sync, stickers, or text boxes.

Built with C# and WPF. MIT licensed.

## Features

- **Pressure-sensitive ink.** Stroke width follows pen pressure, with natural tapering at the start and end of each stroke. Ink under the pen tip is drawn on a dedicated real-time thread, so it does not wait for the UI thread.
- **Pen and finger are kept separate.** Only the pen writes. One finger pans, two fingers pinch to zoom. Palm and finger touches are ignored while the pen is near the screen.
- **Infinite canvas.** Pure white, with no edges in any direction. Only content near the viewport is rendered, so a page with tens of thousands of strokes still scrolls.
- **Both pen side buttons are used.** Hold the front button (eraser) to erase whole strokes; release it and you are writing again. Hold the rear button (barrel) to draw a lasso, then drag the selected ink to move it.
- **Pages and files.** Flip between pages and add new ones in the bottom-right corner. Create, switch, and delete files in the top-left corner. Each page remembers its own zoom and position.
- **A small floating toolbar.** Six preset colors plus a custom color picker, three pen sizes, eraser, lasso, undo and redo. The toolbar fades while you write.
- **Local auto-save.** Ink is saved silently in `.isf` format, and every file and page is restored the next time you open the app.

## Install

Download `DraftWhiteboard-x.y.z-win-x64.msi` from [Releases](../../releases) and run it. It installs to `Program Files\DraftWhiteboard` and adds a Start menu shortcut. Administrator rights are required.

The .NET runtime is bundled, so nothing else needs to be installed. Requires 64-bit Windows 10 or 11.

The installer is not code-signed, so Windows SmartScreen may warn about an unknown publisher.

## Controls

| Input | Action |
| --- | --- |
| Pen tip | Write |
| Front pen button (hold) or tail eraser | Erase whole strokes |
| Rear pen button (hold) | Lasso select; drag inside the selection to move it |
| One finger | Pan, with inertia |
| Two fingers | Zoom |
| Mouse left / right / middle button | Write / erase / pan |
| Wheel, `Shift`+wheel, `Ctrl`+wheel | Scroll vertically, scroll horizontally, zoom |

| Shortcut | Action |
| --- | --- |
| `Ctrl+Z` / `Ctrl+Y` | Undo / redo |
| `Ctrl +` / `Ctrl -` / `Ctrl+0` | Zoom in / zoom out / reset to 100% |
| `PageUp` / `PageDown` | Previous page / next page |
| `Delete` / `Esc` | Delete the selected ink / clear the selection |

The side buttons are recognized the way MPP pens normally report them: the eraser button makes Windows report the pen as inverted, and the barrel button is the pen's right-click button. If the two buttons are swapped on your pen, please open an issue.

## Where your notes are stored

Notes are saved in `%LOCALAPPDATA%\DraftWhiteboard`:

```
library.json                 file list, current file, pen color and size
files\<id>\notebook.json     page list and the viewport of each page
files\<id>\page-<id>.isf     ink of each page (Ink Serialized Format)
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
.\build.ps1 -Version 1.0.0
```

## How it works

```
src\DraftWhiteboard\
  Ink\InkSurface.cs          canvas control: input routing, viewport, erasing, lasso, undo
  Ink\WetInkRenderer.cs      real-time ink (DynamicRenderer, runs on the pen thread)
  Ink\StrokeTessellator.cs   midpoint quadratic Bezier fitting and pressure outline
  Ink\TileRasterizer.cs      background tile rasterizer (analytic anti-aliasing, CPU only)
  Ink\InkPage.cs             page, sparse multi-level grid index, undo stack
  Storage\                   multi-file library and .isf auto-save
  MainWindow.xaml(.cs)       toolbar, pager, file list
installer\                   WiX installer project
```

- **Input routing.** A `StylusPlugIn` on the real-time pen thread checks the digitizer type, and only pen packets produce ink. Touch goes through WPF manipulation events. Touches are dropped while the pen is hovering, writing, or within 250 ms of leaving, and so are large contact areas.
- **Infinite canvas.** The canvas has no size. Strokes live in a sparse multi-level grid keyed by cell coordinates (cells at level L are 512·2^L wide), and a tile only exists where something has been written.
- **Rendering.** Tiles near the viewport are rasterized to bitmaps on the thread pool, so panning only moves textures. A freshly written stroke is first drawn as a vector overlay on its tile and merged into the bitmap in the background shortly after. Above roughly 2.5 device pixels per unit, tiles fall back to vector rendering.
- **Saving.** The UI thread only takes a snapshot. Serialization and disk writes happen on a background thread, using a temporary file followed by an atomic replace.

Developer switches: `--stress N` generates N random strokes, and `--stress N --bench` runs an automated panning benchmark and writes the result to `bench.txt` in the data folder.

## Known limitations

- Panning a very dense page gets slower when zoomed far in.
- Stacking order between strokes in neighboring tiles is approximate.
- Single pages cannot be deleted and files cannot be renamed yet. A selection can be moved or deleted, but not scaled or copied.

## License

[MIT](LICENSE)
