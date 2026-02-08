using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using iText.Kernel.Colors;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Data;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using IOPath = System.IO.Path;
using PDFRectangle = iText.Kernel.Geom.Rectangle;

namespace PdfMultiPicker
{
    public static class PdfProcessor
    {
        public record FilterResult(int PdfPagesScanned, int BlocksFound, int BlocksKept);

        // ----------------- Tunables -----------------

        // Ignore top band (Merchant/Total Order/Total SKU/Total Picks etc.)
        private const float HeaderCutoffFromTop = 90f;        // points

        // Ignore bottom band (page number like 15/23, footer texts)
        private const float FooterCutoffFromBottom = 45f;     // points

        // IMPORTANT: Keep 0 to avoid narrowing output
        private const float RightCutoffWidth = 0f;            // points

        // Text grouping tolerance
        private const float MergeSameLineY = 2.0f;

        // Block rect padding + minimum height
        private const float Padding = 2.0f;
        private const float MinBlockHeight = 30f;

        // When auto-detecting left digit column, accept digits within this X range of the left-most digit
        private const float LeftDigitColumnTolerance = 25f;

        // Output packing (multiple blocks per page)
        private const float OutMarginLeft = 0f;
        private const float OutMarginTop = 12f;
        private const float OutMarginBottom = 12f;
        private const float OutBlockGap = 10f;

        // Block number: digit-only token
        private static readonly Regex BlockNoRegex = new(@"^\d{1,4}$", RegexOptions.Compiled);

        // Item row: SKU = first token, QTY = last numeric token
        private static readonly Regex ItemRowRegex = new(
            @"^(?<sku>\S+)\s+.+?\s+(?<qty>\d+(?:\.\d+)?)\s*$",
            RegexOptions.Compiled);

        // ----------------- Public APIs -----------------

        public static FilterResult FilterBlocksKeepOriginalLayout(
            string inputPdfPath,
            string outputPdfPath,
            Action<int, int>? onProgress = null)
        {
            return FilterBlocksKeepOriginalLayoutDebug(
                inputPdfPath,
                outputPdfPath,
                debugPdfPath: null,
                debugLogPath: null,
                onProgress: onProgress);
        }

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

            // Use FileStream so file/permission issues are clear
            using var outStream = new FileStream(outputPdfPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var writerOut = new PdfWriter(outStream);
            using var destOut = new PdfDocument(writerOut);

            PdfDocument? debugDoc = null;
            FileStream? dbgStream = null;
            PdfWriter? dbgWriter = null;

            if (!string.IsNullOrWhiteSpace(debugPdfPath))
            {
                Directory.CreateDirectory(IOPath.GetDirectoryName(debugPdfPath!)!);
                dbgStream = new FileStream(debugPdfPath!, FileMode.Create, FileAccess.Write, FileShare.None);
                dbgWriter = new PdfWriter(dbgStream);
                debugDoc = new PdfDocument(dbgWriter);
            }

            var log = new StringBuilder();

            int totalPages = src.GetNumberOfPages();
            int blocksFound = 0;
            int blocksKept = 0;

            // ---- Output packing state (full-size pages) ----
            PdfPage? outPage = null;
            PageSize? outPageSize = null;
            float cursorY = 0f;

            for (int p = 1; p <= totalPages; p++)
            {
                onProgress?.Invoke(p, totalPages);

                var page = src.GetPage(p);
                var pageSize = page.GetPageSize();

                // Output pages use original page size (from first page)
                outPageSize ??= new PageSize(pageSize);

                // Define content area on this source page (ignore header/footer)
                float contentTop = pageSize.GetTop() - HeaderCutoffFromTop;
                float contentBottom = pageSize.GetBottom() + FooterCutoffFromBottom;

                float contentLeft = pageSize.GetLeft();
                float contentWidth = pageSize.GetWidth() - RightCutoffWidth;
                if (contentWidth < 100) contentWidth = pageSize.GetWidth();

                // Extract positioned text chunks
                List<TextChunk> chunks;
                try
                {
                    var listener = new TextChunkListener();
                    new PdfCanvasProcessor(listener).ProcessPageContent(page);
                    chunks = listener.Chunks;
                }
                catch (Exception ex)
                {
                    log.AppendLine($"[Page {p}] ERROR ProcessPageContent: {ex}");
                    if (debugDoc != null) CopyFullPageToDebug(src, debugDoc, p);
                    continue;
                }

                if (chunks.Count == 0)
                {
                    log.AppendLine($"[Page {p}] No text chunks.");
                    if (debugDoc != null) CopyFullPageToDebug(src, debugDoc, p);
                    continue;
                }

                // Build logical lines (used for block-text extraction)
                var lines = BuildLines(chunks);

                // 1) Find digit-only chunks inside the content area (ignore header/footer)
                var digitChunks = chunks
                    .Where(c => BlockNoRegex.IsMatch(c.Text.Trim()))
                    .Where(c => c.Y <= contentTop && c.Y >= contentBottom)
                    .ToList();

                if (digitChunks.Count == 0)
                {
                    log.AppendLine($"[Page {p}] No digit-only chunks inside content area.");
                    if (debugDoc != null) CopyFullPageToDebug(src, debugDoc, p);
                    continue;
                }

                // 2) Auto-detect left-most digit column
                float minDigitX = digitChunks.Min(c => c.X);

                var startMarkers = digitChunks
                    .Where(c => c.X <= minDigitX + LeftDigitColumnTolerance)
                    .OrderByDescending(c => c.Y)
                    .ToList();

                // 3) Group by Y into starts
                var starts = new List<(float Y, string BlockNo)>();
                foreach (var m in startMarkers)
                {
                    if (starts.Count == 0 || Math.Abs(starts[^1].Y - m.Y) > MergeSameLineY)
                        starts.Add((m.Y, m.Text.Trim()));
                }

                log.AppendLine($"[Page {p}] DigitChunks={digitChunks.Count}, minDigitX={minDigitX:0.##}, StartMarkers={startMarkers.Count}, Starts={starts.Count}");

                if (starts.Count == 0)
                {
                    log.AppendLine($"[Page {p}] Starts=0 after grouping.");
                    if (debugDoc != null) CopyFullPageToDebug(src, debugDoc, p);
                    continue;
                }

                // 4) Build block rectangles by slicing from one start to next start.
                // Clamp into contentTop/contentBottom (ignores header/footer).
                var rects = new List<(PDFRectangle Rect, string BlockNo)>();
                for (int i = 0; i < starts.Count; i++)
                {
                    float topY = Math.Min(starts[i].Y + Padding, contentTop);

                    float bottomY = (i == starts.Count - 1)
                        ? contentBottom
                        : Math.Max(starts[i + 1].Y - Padding, contentBottom);

                    if (bottomY >= topY) continue;

                    float height = topY - bottomY;
                    if (height < MinBlockHeight) continue;

                    var r = new PDFRectangle(contentLeft, bottomY, contentWidth, height);
                    rects.Add((r, starts[i].BlockNo));
                }

                blocksFound += rects.Count;
                log.AppendLine($"[Page {p}] Detected blocks: {rects.Count}");

                // Prepare debug page overlay
                PdfPage? debugPage = null;
                PdfCanvas? debugCanvas = null;
                if (debugDoc != null)
                {
                    debugPage = CopyFullPageToDebug(src, debugDoc, p);
                    debugCanvas = new PdfCanvas(debugPage);
                }

                // 5) Evaluate each block
                foreach (var (rect, blockNo) in rects)
                {
                    string blockText = ExtractTextInRect(lines, rect);
                    bool keep = BlockMatches(blockText);

                    if (keep)
                    {
                        try
                        {
                            // Pack block onto output page (full original size), never split
                            PackBlockOntoOutput(src, destOut, p, rect, outPageSize, ref outPage, ref cursorY);
                            blocksKept++;
                        }
                        catch (Exception ex)
                        {
                            log.AppendLine($"  - Block {blockNo}: PACK/COPY ERROR: {ex}");
                        }
                    }

                    if (debugCanvas != null)
                        DrawDebugRect(debugCanvas, rect, keep);

                    log.AppendLine($"  - Block {blockNo}: {(keep ? "KEEP" : "SKIP")}");
                }

                log.AppendLine();
            }

            // Write debug log if requested
            if (!string.IsNullOrWhiteSpace(debugLogPath))
            {
                Directory.CreateDirectory(IOPath.GetDirectoryName(debugLogPath!)!);
                File.WriteAllText(debugLogPath!, log.ToString(), Encoding.UTF8);
            }

            debugDoc?.Close();
            dbgWriter?.Close();
            dbgStream?.Close();

            destOut.Close();
            src.Close();

            return new FilterResult(totalPages, blocksFound, blocksKept);
        }

        // ----------------- Matching logic -----------------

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

            int skuRowCount = 0;
            bool anyQtyMoreThan1 = false;

            foreach (var l in normalizedLines)
            {
                if (BlockNoRegex.IsMatch(l)) continue;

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

        // ----------------- Output packing (full page size) -----------------

        private static void PackBlockOntoOutput(
            PdfDocument src,
            PdfDocument dest,
            int srcPageNum,
            PDFRectangle rect,
            PageSize outPageSize,
            ref PdfPage? outPage,
            ref float cursorY)
        {
            // Ensure output page exists
            if (outPage == null)
            {
                outPage = dest.AddNewPage(outPageSize);
                cursorY = outPageSize.GetTop() - OutMarginTop;
            }

            float blockH = rect.GetHeight();

            // If block cannot fit in remaining space, start a new page
            if (cursorY - blockH < outPageSize.GetBottom() + OutMarginBottom)
            {
                outPage = dest.AddNewPage(outPageSize);
                cursorY = outPageSize.GetTop() - OutMarginTop;
            }

            // Destination position (stack top-down)
            float destX = outPageSize.GetLeft() + OutMarginLeft;
            float destY = cursorY - blockH;

            DrawRectOntoPage(src, dest, srcPageNum, rect, outPage, destX, destY);

            // Move cursor down with gap
            cursorY = destY - OutBlockGap;
        }

        private static void DrawRectOntoPage(
            PdfDocument src,
            PdfDocument dest,
            int srcPageNum,
            PDFRectangle rect,
            PdfPage destPage,
            float destX,
            float destY)
        {
            var form = src.GetPage(srcPageNum).CopyAsFormXObject(dest);
            var canvas = new PdfCanvas(destPage);

            canvas.SaveState();

            // Clip to block region at destination position
            canvas.Rectangle(destX, destY, rect.GetWidth(), rect.GetHeight());
            canvas.Clip();
            canvas.EndPath();

            // Translate source page so rect maps to destination
            canvas.AddXObjectAt(form, destX - rect.GetX(), destY - rect.GetY());

            canvas.RestoreState();
        }

        // ----------------- Debug overlay -----------------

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

        private static void DrawDebugRect(PdfCanvas canvas, PDFRectangle rect, bool keep)
        {
            canvas.SaveState();
            canvas.SetLineWidth(1.5f);
            canvas.SetStrokeColor(keep ? ColorConstants.GREEN : ColorConstants.RED);
            canvas.Rectangle(rect.GetX(), rect.GetY(), rect.GetWidth(), rect.GetHeight());
            canvas.Stroke();
            canvas.RestoreState();
        }

        // ----------------- Text extraction -----------------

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
                if (w < 1f) w = txt.Length * 4f;

                Chunks.Add(new TextChunk(txt, x, y, w, h));
            }

            public ICollection<EventType> GetSupportedEvents()
                => new HashSet<EventType> { EventType.RENDER_TEXT };
        }

        private sealed record TextLine(string Text, float Y, float MinX, float MaxX, PDFRectangle Bounds);

        private static List<TextLine> BuildLines(List<TextChunk> chunks)
        {
            var grouped = new List<List<TextChunk>>();

            foreach (var c in chunks.OrderByDescending(c => c.Y).ThenBy(c => c.X))
            {
                var g = grouped.FirstOrDefault(gp => Math.Abs(gp[0].Y - c.Y) <= MergeSameLineY);
                if (g == null) grouped.Add(new List<TextChunk> { c });
                else g.Add(c);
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

                var bounds = new PDFRectangle(minX, minY, maxX - minX, maxY - minY);
                lines.Add(new TextLine(text, y, minX, maxX, bounds));
            }

            return lines.OrderByDescending(l => l.Y).ThenBy(l => l.MinX).ToList();
        }

        private static string ExtractTextInRect(List<TextLine> lines, PDFRectangle rect)
        {
            var inside = lines.Where(l =>
            {
                var b = l.Bounds;
                float midX = b.GetX() + b.GetWidth() / 2f;
                float midY = b.GetY() + b.GetHeight() / 2f;

                return midX >= rect.GetLeft() && midX <= rect.GetRight()
                    && midY >= rect.GetBottom() && midY <= rect.GetTop();
            });

            return string.Join("\n",
                inside.OrderByDescending(l => l.Y).ThenBy(l => l.MinX).Select(l => l.Text));
        }
    }
}
