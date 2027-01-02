# Changelog

All notable changes to GUIGrab are listed here.

## [1.0.0] - 2026-12-28

Initial open-source release under GNU GPLv3.

### Features
- **GIF and Windows video decoding:** Opens GIFs cleanly (handling partial frames, transparency, and disposal modes) plus `.mp4`, `.mov`, `.wmv`, `.m4v`, `.avi`, and `.webm` natively through Windows Media Foundation with no FFmpeg needed.
- **Smart UI change detection:** Filters out minor mouse jitter, waits for animations to settle before locking a screenshot, skips screens you already visited, and includes Major, Balanced, and Detailed presets.
- **Ignore region masks:** Draw boxes over animated clocks, meters, or webcams so they don't trigger false captures.
- **Desktop UI:** Dark-themed Windows app with Prev/Current/Next preview, draggable sensitivity timeline, hoverable frame strip, pixel-diff overlay (`D`), and keyboard shortcuts.
- **Batch export & CLI:** Drag-and-drop folder batching, PNG/JPG export that won't overwrite existing files, optional JSON manifests, and full `--cli` / `--self-test` command-line support.
