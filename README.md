# PdfMultiPicker (WinForms)

Filters "block rows" from a pick-list style PDF and outputs a new PDF that **keeps the original layout** by clipping/copying only matching block regions.

## Filter condition (per block)
Keep block if:
- Any line item has **QTY > 1**, OR
- The block contains **more than one SKU row**

## Outputs
- `multiple-<original>.pdf` (filtered output)
- If you check **Generate debug PDF + log**:
  - `debug-<original>.pdf` (full pages with rectangles: GREEN kept, RED skipped)
  - `debug-<original>.log.txt`

## Build requirements
- Windows
- .NET 8 SDK (or Visual Studio 2022)

## NuGet
The project references **itext7**.

## Notes / Tuning
Block detection assumes the block number (e.g. 1,2,3...) is in the left column. If your PDFs differ, adjust constants in `PdfProcessor.cs`:
- `LeftColumnMaxX`
- `MinBlockHeight`
- Footer detection keywords, etc.
