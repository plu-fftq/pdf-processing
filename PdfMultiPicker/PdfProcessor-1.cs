using iText.Kernel.Colors;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Data;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using static System.Windows.Forms.VisualStyles.VisualStyleElement.ProgressBar;
using IOPath = System.IO.Path;
using PDFRect = iText.Kernel.Geom.Rectangle;

namespace PdfMultiPicker
{
    public static class PdfProcessor
    {
        public record FilterResult(int PdfPagesScanned, int BlocksFound, int BlocksKept);

        // --- Tuning knobs (works for your sample; adjust if needed) ---
        private const float LeftColumnMaxX = 140f;     // block numbers near left edge
        private const float MergeSameLineY = 2.0f;     // group chunks on same baseline
        private const float Padding = 2.0f;            // padding around clipped region
        private const float MinBlockHeight = 30f;

        // A "block number" line: only digits like "1", "23", "104"
        private static readonly Regex BlockNoRegex = new(@"^\d{1,4}$", RegexOptions.Compiled);

        // Item row heuristic: SKU digits ... qty at end
        private static readonly Regex ItemRowRegex = new(
            @"^(?<sku>\d+)\s+.+\s+(?<qty>\d+(?:\.\d+)?)$",
            RegexOptions.Compiled);

        /// <summary>
        /// Debug-capable method:
        /// - Writes the filtered output PDF (layout preserved via clip-copy).
        /// - If debugPdfPath is set: writes a debug PDF with rectangles (green kept / red skipped).
        /// - If debugLogPath is set: writes a debug text log.
        /// </summary>
        public static FilterResult FilterBlocksKeepOriginalLayoutDebug(
            string inputPdfPath,
            string outputPdfPath,
            string? debugPdfPath,
            string? debugLogPath,
            Action<int, int>? onProgress = null)
        {
            using var reader = new PdfReader(inputPdfPath);
            using var src = new PdfDocument(reader);

            Directory.CreateDirectory(IOPath.GetDirectoryName(outputPdfPath)!);

            using var writerOut = new PdfWriter(outputPdfPath);
            using var destOut = new PdfDocument(writerOut);

            PdfDocument? debugDoc = null;
            PdfWriter? debugWriter = null;

            if (!string.IsNullOrWhiteSpace(debugPdfPath))
            {
                Directory.CreateDirectory(IOPath.GetDirectoryName(debugPdfPath)!);
                debugWriter = new PdfWriter(debugPdfPath);
                debugDoc = new PdfDocument(debugWriter);
            }

            var log = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(debugLogPath))
            {
                Directory.CreateDirectory(IOPath.GetDirectoryName(debugLogPath)!);
            }

            int totalPages = src.GetNumberOfPages();
            int blocksFound = 0;
            int blocksKept = 0;

            for (int p = 1; p <= totalPages; p++)
            {
                onProgress?.Invoke(p, totalPages);

                var page = src.GetPage(p);
                var pageSize = page.GetPageSize();

                // Extract positioned text chunks
                var listener = new TextChunkListener();
                new PdfCanvasProcessor(listener).ProcessPageContent(page);
                var chunks = listener.Chunks;
                if (chunks.Count == 0)
                {
                    log.AppendLine($"[Page {p}] No text chunks found.");
                    if (debugDoc != null) CopyFullPageToDebug(src, debugDoc, p);
                    continue;
                }

                // Build logical lines
                var lines = BuildLines(chunks);


                /**var startMarkers = chunks
                   .Where(c => c.X <= LeftColumnMaxX && BlockNoRegex.IsMatch(c.Text.Trim()))
                   .OrderByDescending(c => c.Y)
                   .ToList();
                */
                // Digit-only chunks (candidate row numbers)
                var digitChunks = chunks
                    .Where(c => BlockNoRegex.IsMatch(c.Text.Trim()))
                    .ToList();

                if (digitChunks.Count == 0)
                {
                    log.AppendLine($"[Page {p}] No digit chunks found at all.");
                    if (debugDoc != null) CopyFullPageToDebug(src, debugDoc, p);
                    continue;
                }

                // Auto-pick the left-most digit column (row numbers column)
                float minDigitX = digitChunks.Min(c => c.X);
                const float leftColumnTolerance = 25f; // adjust 15..40 if needed

                var startMarkers = digitChunks
                    .Where(c => c.X <= minDigitX + leftColumnTolerance)
                    .OrderByDescending(c => c.Y)
                    .ToList();

                // Group by Y to avoid duplicates on same baseline
                /**var starts = new List<(float Y, string BlockNo)>();
                foreach (var m in startMarkers)
                {
                    if (starts.Count == 0 || Math.Abs(starts[^1].Y - m.Y) > MergeSameLineY)
                        starts.Add((m.Y, m.Text.Trim()));
                }

                log.AppendLine($"[Page {p}] DigitChunks={digitChunks.Count}, minDigitX={minDigitX:0.##}, StartMarkers={startMarkers.Count}, Starts={starts.Count}");

                if (starts.Count == 0)
                {
                    log.AppendLine($"[Page {p}] No block starts detected after left-column clustering.");
                    if (debugDoc != null) CopyFullPageToDebug(src, debugDoc, p);
                    continue;
                }*/

                // group markers by Y so we don't get duplicates
                var starts = new List<(float Y, string BlockNo)>();
            foreach (var m in startMarkers)
            {
                if (starts.Count == 0 || Math.Abs(starts[^1].Y - m.Y) > MergeSameLineY)
                    starts.Add((m.Y, m.Text.Trim()));
            }

            if (starts.Count == 0)
            {
                log.AppendLine($"[Page {p}] No block starts detected (chunk mode).");
                if (debugDoc != null) CopyFullPageToDebug(src, debugDoc, p);
                continue;
            }
            // Find footer top (avoid grabbing footer area)
            float footerTopY = FindFooterTopY(lines) ?? pageSize.GetBottom();

                // Build block rectangles
                var rects = new List<(PDFRect Rect, string BlockNo)>();
                for (int i = 0; i < starts.Count; i++)
                {
                    float topY = starts[i].Y + Padding;
                    float bottomY = (i == starts.Count - 1)
                        ? footerTopY
                        : Math.Max(footerTopY, starts[i + 1].Y - Padding);

                    float height = topY - bottomY;
                    if (height < MinBlockHeight) continue;

                    var r = new PDFRect(pageSize.GetLeft(), bottomY, pageSize.GetWidth(), height);
                    //rects.Add((r, starts[i].BlockNo));
                    rects.Add((r, starts[i].Item2));
                }

                blocksFound += rects.Count;
                log.AppendLine($"[Page {p}] Detected blocks: {rects.Count}");

                // Prepare debug page: copy full original page, then draw rectangles on top
                PdfPage? debugPage = null;
                PdfCanvas? debugCanvas = null;
                if (debugDoc != null)
                {
                    debugPage = CopyFullPageToDebug(src, debugDoc, p);
                    debugCanvas = new PdfCanvas(debugPage);
                }

                // Evaluate each block
                int keptOnThisPage = 0;
                foreach (var (rect, blockNo) in rects)
                {
                    string blockText = ExtractTextInRect(lines, rect);
                    bool keep = BlockMatches(blockText);

                    if (keep)
                    {
                        CopyRectToOutput(src, destOut, p, rect);
                        blocksKept++;
                        keptOnThisPage++;
                    }

                    if (debugCanvas != null)
                    {
                        DrawDebugRect(debugCanvas, rect, keep);
                    }

                    log.AppendLine($"  - Block {blockNo}: {(keep ? "KEEP" : "SKIP")}  Rect=[x={rect.GetX():0.0}, y={rect.GetY():0.0}, w={rect.GetWidth():0.0}, h={rect.GetHeight():0.0}]");
                }

                log.AppendLine($"[Page {p}] Kept blocks: {keptOnThisPage}");
                log.AppendLine();
            }

            debugDoc?.Close();
            debugWriter?.Close();

            destOut.Close();
            src.Close();

            if (!string.IsNullOrWhiteSpace(debugLogPath))
            {
                File.WriteAllText(debugLogPath!, log.ToString(), Encoding.UTF8);
            }

            return new FilterResult(totalPages, blocksFound, blocksKept);
        }

        // Condition: QTY > 1 OR multiple SKU rows
        private static bool BlockMatches(string blockText)
        {
            if (string.IsNullOrWhiteSpace(blockText))
                return false;

            var normalizedLines = blockText
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => Regex.Replace(l.Trim(), @"\s+", " "))
                .ToList();

            // Find header "SKU ... QTY"
            int headerIndex = normalizedLines.FindIndex(l =>
                l.IndexOf("SKU", StringComparison.OrdinalIgnoreCase) >= 0 &&
                l.IndexOf("QTY", StringComparison.OrdinalIgnoreCase) >= 0);

            if (headerIndex < 0) return false;

            int skuRowCount = 0;
            bool anyQtyMoreThan1 = false;

            foreach (var l in normalizedLines.Skip(headerIndex + 1))
            {
                if (BlockNoRegex.IsMatch(l)) break;

                var m = ItemRowRegex.Match(l);
                if (!m.Success) continue;

                skuRowCount++;

                if (decimal.TryParse(m.Groups["qty"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var qty))
                {
                    if (qty > 1m) anyQtyMoreThan1 = true;
                }
            }

            return skuRowCount > 1 || anyQtyMoreThan1;
        }

        // Copy a rectangular region from source page into a new page in output PDF (preserve original look)
        private static void CopyRectToOutput(PdfDocument src, PdfDocument dest, int srcPageNum, PDFRect rect)
        {
            var newPage = dest.AddNewPage(new PageSize(rect.GetWidth(), rect.GetHeight()));

            var form = src.GetPage(srcPageNum).CopyAsFormXObject(dest);
            var canvas = new PdfCanvas(newPage);

            canvas.SaveState();
            canvas.Rectangle(0, 0, rect.GetWidth(), rect.GetHeight());
            canvas.Clip();
            canvas.EndPath();

            canvas.AddXObjectAt(form, -rect.GetX(), -rect.GetY());

            canvas.RestoreState();
        }

        // ---- Debug helpers ----
        private static PdfPage CopyFullPageToDebug(PdfDocument src, PdfDocument debugDoc, int srcPageNum)
        {
            var srcPage = src.GetPage(srcPageNum);
            var pageSize = srcPage.GetPageSize();

            var dbgPage = debugDoc.AddNewPage(new PageSize(pageSize.GetWidth(), pageSize.GetHeight()));

            var form = srcPage.CopyAsFormXObject(debugDoc);
            var canvas = new PdfCanvas(dbgPage);
            canvas.AddXObjectAt(form, 0, 0);

            return dbgPage;
        }

        private static void DrawDebugRect(PdfCanvas canvas, PDFRect rect, bool keep)
        {
            canvas.SaveState();

            canvas.SetLineWidth(1.5f);
            canvas.SetStrokeColor(keep ? ColorConstants.GREEN : ColorConstants.RED);

            canvas.Rectangle(rect.GetX(), rect.GetY(), rect.GetWidth(), rect.GetHeight());
            canvas.Stroke();

            canvas.RestoreState();
        }

        // ---- Text extraction with coordinates ----
        private sealed record TextChunk(string Text, float X, float Y, float W, float H);

        private sealed class TextChunkListener : IEventListener
        {
            public List<TextChunk> Chunks { get; } = new();

            public void EventOccurred(IEventData data, EventType type)
            {
                if (type != EventType.RENDER_TEXT) return;

                var tri = (TextRenderInfo)data;
                var txt = tri.GetText();
                if (string.IsNullOrWhiteSpace(txt)) return;

                var start = tri.GetBaseline().GetStartPoint();
                var end = tri.GetBaseline().GetEndPoint();
                var ascent = tri.GetAscentLine().GetEndPoint();

                float x = start.Get(0);
                float y = start.Get(1);
                float w = Math.Abs(end.Get(0) - x);
                float h = Math.Abs(ascent.Get(1) - y);
                if (h < 1f) h = 8f;

                Chunks.Add(new TextChunk(txt, x, y, Math.Max(1f, w), h));
            }

            public ICollection<EventType> GetSupportedEvents()
                => new HashSet<EventType> { EventType.RENDER_TEXT };
        }

        private sealed record TextLine(string Text, float Y, float MinX, float MaxX, PDFRect Bounds);

        private static List<TextLine> BuildLines(List<TextChunk> chunks)
        {
            var grouped = new List<List<TextChunk>>();

            foreach (var c in chunks.OrderByDescending(c => c.Y).ThenBy(c => c.X))
            {
                var g = grouped.FirstOrDefault(gp => Math.Abs(gp[0].Y - c.Y) <= MergeSameLineY);
                if (g == null)
                    grouped.Add(new List<TextChunk> { c });
                else
                    g.Add(c);
            }

            var lines = new List<TextLine>();
            foreach (var g in grouped)
            {
                var ordered = g.OrderBy(x => x.X).ToList();

                string text = string.Join(" ", ordered.Select(x => x.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
                text = Regex.Replace(text.Trim(), @"\s+", " ");

                float y = ordered.Average(x => x.Y);
                float minX = ordered.Min(x => x.X);
                float maxX = ordered.Max(x => x.X + x.W);

                float minY = ordered.Min(x => x.Y);
                float maxY = ordered.Max(x => x.Y + x.H);

                var bounds = new PDFRect(minX, minY, maxX - minX, maxY - minY);
                lines.Add(new TextLine(text, y, minX, maxX, bounds));
            }

            return lines.OrderByDescending(l => l.Y).ThenBy(l => l.MinX).ToList();
        }

        private static float? FindFooterTopY(List<TextLine> lines)
        {
            var footerLine = lines.FirstOrDefault(l =>
                l.Text.Contains("汇总打包单", StringComparison.OrdinalIgnoreCase) ||
                l.Text.Contains("工单编号", StringComparison.OrdinalIgnoreCase));

            return footerLine?.Bounds.GetTop();
        }

        private static string ExtractTextInRect(List<TextLine> lines, PDFRect rect)
        {
            var inside = lines.Where(l =>
            {
                var b = l.Bounds;
                float midX = b.GetX() + b.GetWidth() / 2f;
                float midY = b.GetY() + b.GetHeight() / 2f;

                return midX >= rect.GetLeft() && midX <= rect.GetRight()
                    && midY >= rect.GetBottom() && midY <= rect.GetTop();
            });

            return string.Join("\n", inside
                .OrderByDescending(l => l.Y)
                .ThenBy(l => l.MinX)
                .Select(l => l.Text));
        }
    }
}
