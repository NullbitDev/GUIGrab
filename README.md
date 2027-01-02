<p align="center">
  <img src="docs/assets/banner.png" alt="GUIGrab" width="100%" />
</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-GPLv3-F59E0B?style=flat-square&labelColor=15181D" alt="License: GNU GPLv3" /></a>
  <a href="CHANGELOG.md"><img src="https://img.shields.io/badge/Version-v1.0.0-7CD944?style=flat-square&labelColor=15181D" alt="Version v1.0.0" /></a>
  <img src="https://img.shields.io/badge/.NET-8%20WPF-C8D8EA?style=flat-square&labelColor=15181D" alt=".NET 8 WPF" />
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-2B323D?style=flat-square&labelColor=15181D" alt="Windows 10/11 x64" />
  <img src="https://img.shields.io/badge/Dependencies-Zero%20%7C%20No%20FFmpeg-F0A43B?style=flat-square&labelColor=15181D" alt="Zero Dependencies" />
</p>

# GUIGrab

**GUIGrab** is a lightweight Windows app that pulls clean screenshots out of GIF and video screen recordings (`.gif`, `.mp4`, `.mov`, `.webm`, `.wmv`, `.avi`) without needing FFmpeg or third-party packages.

Instead of dumping hundreds of duplicate frames, it finds the moments where the screen actually changed, waits for animations to finish settling, skips screens you already visited, and lets you block out moving areas like clocks, audio meters, or webcams before exporting PNGs or JPGs.

---

<p align="center">
  <img src="docs/assets/hero-app.png" alt="GUIGrab main window" width="100%" />
</p>

## What it does

- **Handles GIFs and videos natively:** Opens GIFs cleanly (including transparent and partial-frame GIFs) and reads `.mp4`, `.mov`, `.webm`, `.wmv`, `.m4v`, and `.avi` directly through Windows — no FFmpeg required.
- **Skips junk frames automatically:** Ignores small mouse movements and waits for menus or panels to finish sliding in before grabbing the shot.
- **No duplicate screens:** If you open a popup and close it back to the main screen, GUIGrab notices it's the same screen and doesn't save it twice.
- **Ignore-region masks:** Press `M` and draw boxes over animated audio meters, clocks, tickers, or webcam overlays so they don't trigger false screenshots.
- **Live sensitivity slider:** Drag the orange threshold line on the timeline up or down to pick more or fewer screenshots in real time, without reloading the file.
- **Fast visual review:** Preview the previous, current, and next frames side by side, hover across the bottom strip to inspect frames, toggle a pixel-change overlay (`D`), and press `Space` to manually keep or skip any frame.
- **Batch export & CLI:** Drag and drop a whole folder of recordings, or run it from the command line (`--cli`) to automate exports.

<p align="center">
  <img src="docs/assets/feature-ignore-mask.png" alt="Ignore region mask blocking out an animated area" width="92%" />
</p>

---

## How to Get It

### Option 1: Build from Source (Free — GPLv3)
Anyone can clone this repo and build GUIGrab from source for free using the **[.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)** on Windows 10/11 (64-bit):

```powershell
git clone https://github.com/NullbitDev/GUIGrab.git
cd GUIGrab
dotnet build UiGifExtractor.csproj -c Release
.\bin\Release\net8.0-windows\UiGifExtractor.exe
```

*(Note: For `.webm` files, Windows needs Microsoft's free **VP9 Video Extensions** from the Microsoft Store, which comes pre-installed on most Windows 11 PCs.)*

### Option 2: Prebuilt Windows Installer
If you don't want to install the .NET SDK and compile from source, prebuilt Windows installers are distributed separately (not hosted on GitHub Releases) to support ongoing development.

---

## Quick Start

1. **Drop in a file or folder:** Drag a `.gif`, `.mp4`, `.mov`, or `.webm` onto the window (or click **Open GIF / Video** / **Scan Folder**).
2. **Adjust sensitivity:** Pick **Major**, **Balanced**, or **Detailed**, or drag the orange threshold line on the timeline up and down.
3. **Mask noisy areas (optional):** Press `M` and drag rectangles over clocks, live meters, or webcams. Press `Esc` when done.
4. **Review & export:** Hover across the bottom strip to check frames, press `Space` to force-keep or skip any frame, pick your output folder, and click **Export**.

### Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Left` / `Right` | Previous / next frame |
| `Shift + Left` / `Shift + Right` | Jump to previous / next kept frame |
| `Space` | Manually keep or skip the current frame |
| `M` | Draw ignore masks (`Esc` to exit) |
| `D` | Show/hide changed pixels overlay |
| `Mouse Wheel` (on bottom strip) | Scroll through frames |

### Command-Line Usage

```powershell
# Extract screenshots from a single file
UiGifExtractor.exe --cli --input "C:\captures\walkthrough.gif" --output "C:\ui-refs" --preset balanced

# Batch a whole folder at 6 fps with an ignore mask (x,y,w,h from 0 to 1) and JSON manifest
UiGifExtractor.exe --cli --input "C:\captures" --output "C:\ui-refs" --fps 6 --ignore 0.24,0.49,0.73,0.46 --format png --manifest

# Run the built-in self-test
UiGifExtractor.exe --self-test
```

Supported flags: `--cli`, `--input <file-or-dir>`, `--output <dir>`, `--preset major|balanced|detailed`, `--threshold <pct>`, `--fps <rate>`, `--ignore <x,y,w,h>` *(repeatable)*, `--format png|jpg`, `--subfolder`, `--manifest`, `--self-test [work-dir]`.

---

## How It Works

<p align="center">
  <img src="docs/assets/pipeline-diagram.png" alt="GUIGrab extraction pipeline" width="100%" />
</p>

GUIGrab decodes each recording once into small in-memory analysis frames so dragging the threshold line or drawing ignore masks updates results instantly without re-decoding the video. Full-resolution frames are only pulled when previewing or exporting, and exports automatically add `_v2`, `_v3`, etc. so existing screenshots aren't overwritten.

---

## License

GUIGrab is open-source software licensed under the **GNU General Public License v3.0 (GPLv3)**. You are free to use, study, modify, and share the source code under the same license. See [LICENSE](LICENSE) for the full text.

Maintained by [NullbitDev](https://github.com/NullbitDev).
