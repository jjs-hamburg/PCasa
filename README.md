# PCasa – a Picasa-inspired photo manager

For years, I looked for a photo manager that could replace Picasa for my needs. Unable to find a suitable alternative, I developed PCasa myself, solely for my own use.

![PCasa – gallery, folder tree and GPS map](docs/screenshots/pcasa-gallery.webp)

## What PCasa does differently

- **Database:** Individual folders can be indexed and refreshed at any time. Inventory checks, backup and restore are built into the application.
- **Unavailable folders** remain visible, along with their catalogued contents.
- **Folder management:** Folders can be renamed, copied and moved directly within PCasa. When renaming or moving folders, the catalogue is updated without re-indexing the images. This makes organising large photo collections easier.
- **Multiple windows** with cross-window file and folder operations.
- **Metadata** is stored directly in image files where supported by the file format. RAW originals remain unchanged.
- **Image editing:** In addition to basic built-in adjustments, external editors and optional AI services can be integrated.
- **Local data storage:** No cloud connection is required. Local drives, network drives and NAS devices are supported.

## Features

| Area | Features |
|---|---|
| Gallery | Continuous gallery, thumbnails, single-image viewer, slideshow, animated GIFs |
| Organisation | Physical and virtual folders, favourites, drag and drop, multi-selection, batch renaming |
| Search | Tags, filenames, date and image filters, duplicate search |
| Metadata | EXIF, IPTC/XMP, tags, date editing, GPS map and GPX import |
| People | Face recognition, people management, CardDAV and GEDCOM integration |
| Image editing | Cropping, straightening, rotation, tonal adjustments, undo/redo, external editors |
| RAW & panoramas | RAW previews, database-independent RAW/JPEG links, import of externally developed RAW images and panoramas |
| AI (optional) | ChatGPT and Gemini, image editing and generation, prompt library with placeholders, batch processing |
| Task Manager | Prioritisation and resumption of background jobs, progress and error reporting |
| Database | Inventory checks, backup, restore, optimisation |

## Download

[Windows installer (Releases)](https://github.com/jjs-hamburg/PCasa/releases) · [Development and tests](https://github.com/jjs-hamburg/PCasa/actions)

**Platform:** Windows x64 (.NET 10 / WPF) · **Languages:** German and English · **Status:** Alpha

A cross-platform Avalonia prototype is being tested separately.

[Architecture](docs/architecture.md) · [Data storage](docs/database.md) · [Technology and build](docs/technology.md) · [Licence](LICENSE)
