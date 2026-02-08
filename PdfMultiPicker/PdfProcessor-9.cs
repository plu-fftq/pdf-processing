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
using IOPath = System.IO.Path;
using PDFRect = iText.Kernel.Geom.Rectangle;

namespace PdfMultiPicker
{
    public static class PdfProcessor
    {
        public record FilterResult(int PdfPagesScanned, int BlocksFound, int BlocksKept, int BlocksFailedStructure);

        // ----- Tunables -----
        private const float HeaderCutoffFromTop = 90f;
        private const float FooterCutoffFromBottom = 45f;
        private const float RightCutoffWidth = 0f;

        // Path detection tolerances
        private const float VX_Tol = 1.2f;
        private const float HY_Tol = 1.2f;

        // Consider "page-wide" table borders and separators only (filters out barcode bars)
        private const float MinOuterVertLenRatio = 0.55f;   // of content height
        private const float MinSeparatorWidthRatio = 0.80f; // of table width

        // When mapping a row number to its top separator, we search above number-top within this range
        private const float TopSearchMaxGap = 80f;

        // Expand final crop rect slightly so strokes/text aren't clipped
        private const float PadX = 2.0f;
        private const float PadY = 2.0f;

        // Output packing
        private const float OutMarginLeft = 0f;
        private const float OutMarginTop = 10f;
        private const float OutMarginBottom = 10f;
        private const float OutBlockGap = 12f;

        private static readonly Regex BlockNoRegex = new(@"^\d{1,4}$", RegexOptions.Compiled);
        private static readonly Regex ItemRowRegex = new(
            @"^(?<sku>\S+)\s+.+?\s+(?<qty>\d+(?:\.\d+)?)\s*$",
            RegexOptions.Compiled);

        // ---------------- Public APIs ----------------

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
            int blocksFailedStructure = 0;

            // Output packing state
            PdfPage? outPage = null;
            float cursorY = 0f;

            for (int p = 1; p <= totalPages; p++)
            {
                onProgress?.Invoke(p, totalPages);

                var srcPage = src.GetPage(p);
                var pageRect = srcPage.GetPageSizeWithRotation();

                float contentTop = pageRect.GetTop() - HeaderCutoffFromTop;
                float contentBottom = pageRect.GetBottom() + FooterCutoffFromBottom;
                float contentLeft = pageRect.GetLeft();
                float contentRight = pageRect.GetRight() - RightCutoffWidth;

                var collector = new PageCollector();
                try
                {
                    new PdfCanvasProcessor(collector).ProcessPageContent(srcPage);
                }
                catch (Exception ex)
                {
                    log.AppendLine($"[Page {p}] ERROR ProcessPageContent: {ex}");
                    if (debugDoc != null) CopyFullPageToDebug(src, debugDoc, p);
                    continue;
                }

                var chunks = collector.TextChunks;
                var segs = collector.PathSegments;

                log.AppendLine($"[Page {p}] TextChunks={chunks.Count}, PathSegs={segs.Count}");

                // Debug overlay page
                PdfPage? debugPage = null;
                PdfCanvas? debugCanvas = null;
                if (debugDoc != null)
                {
                    debugPage = CopyFullPageToDebug(src, debugDoc, p);
                    debugCanvas = new PdfCanvas(debugPage);
                }

                // Build text lines for matching rules
                var lines = BuildLines(chunks);

                // Identify row number candidates in content area
                var rowNums = chunks
                    .Where(c => BlockNoRegex.IsMatch(c.Text.Trim()))
                    .Where(c => c.MidY <= contentTop && c.MidY >= contentBottom)
                    .OrderByDescending(c => c.MidY)
                    .ToList();

                if (rowNums.Count == 0)
                {
                    log.AppendLine($"[Page {p}] No row numbers found.");
                    log.AppendLine();
                    continue;
                }

                // Derive outer table borders (left/right) from long vertical lines
                if (!TryGetOuterTableBorders(segs, contentLeft, contentRight, contentBottom, contentTop,
                        out float xLeftOuter, out float xRightOuter, out string borderFail))
                {
                    blocksFailedStructure += rowNums.Count;
                    log.AppendLine($"[Page {p}] STRUCTURE FAIL: {borderFail}");
                    log.AppendLine();
                    continue;
                }

                // Derive horizontal separators spanning across the table width
                var separators = GetHorizontalSeparators(segs, xLeftOuter, xRightOuter, contentBottom, contentTop);
                if (separators.Count == 0)
                {
                    blocksFailedStructure += rowNums.Count;
                    log.AppendLine($"[Page {p}] STRUCTURE FAIL: No horizontal separators detected across table width.");
                    log.AppendLine();
                    continue;
                }

                // For each row number: find its top separator line (above the number's TOP, not midpoint)
                var tops = new List<(TextChunk rn, float yTop)>();
                foreach (var rn in rowNums)
                {
                    float rnTop = rn.Y + rn.H; // top of glyph box
                    float? yTop = FindNearestSeparatorAbove(separators, rnTop, TopSearchMaxGap);
                    if (yTop == null)
                    {
                        blocksFailedStructure++;
                        log.AppendLine($"  - Row {rn.Text.Trim()} FAIL: No top separator above rnTop={rnTop:0.#}");
                        if (debugCanvas != null)
                            DrawDebugRect(debugCanvas, new PDFRect(rn.X - 2, rn.Y - 2, rn.W + 4, rn.H + 4), keep: false);
                        continue;
                    }
                    tops.Add((rn, yTop.Value));
                }

                if (tops.Count == 0)
                {
                    log.AppendLine($"[Page {p}] No valid blocks after top mapping.");
                    log.AppendLine();
                    continue;
                }

                // Sort by yTop descending (page top -> bottom) and de-duplicate near-equal tops
                tops = tops.OrderByDescending(t => t.yTop).ToList();

                // Build blocks: top = yTop[i], bottom = yTop[i+1]; last block bottom from next separator below or contentBottom
                for (int i = 0; i < tops.Count; i++)
                {
                    var rn = tops[i].rn;
                    float yTop = tops[i].yTop;

                    float yBottom;
                    if (i < tops.Count - 1)
                    {
                        yBottom = tops[i + 1].yTop;
                    }
                    else
                    {
                        // last block: choose nearest separator below rn bottom, else contentBottom
                        float rnBottom = rn.Y;
                        float? below = FindNearestSeparatorBelow(separators, rnBottom, 300f);
                        yBottom = below ?? contentBottom;
                    }

                    // Ensure top is above bottom
                    if (yTop <= yBottom + 2f)
                    {
                        blocksFailedStructure++;
                        log.AppendLine($"  - Row {rn.Text.Trim()} FAIL: yTop<=yBottom ({yTop:0.#} <= {yBottom:0.#})");
                        continue;
                    }

                    var rect = new PDFRect(
                        Math.Max(contentLeft, xLeftOuter - PadX),
                        Math.Max(contentBottom, yBottom - PadY),
                        Math.Min(contentRight, xRightOuter + PadX) - Math.Max(contentLeft, xLeftOuter - PadX),
                        Math.Min(contentTop, yTop + PadY) - Math.Max(contentBottom, yBottom - PadY)
                    );

                    if (rect.GetWidth() <= 0 || rect.GetHeight() <= 0)
                    {
                        blocksFailedStructure++;
                        log.AppendLine($"  - Row {rn.Text.Trim()} FAIL: rect empty after clamp.");
                        continue;
                    }

                    blocksFound++;

                    string blockText = ExtractTextInRect(lines, rect);
                    bool keep = BlockMatches(blockText);

                    if (keep)
                    {
                        try
                        {
                            PackBlockOntoOutput(src, destOut, p, rect, srcPage, ref outPage, ref cursorY);
                            blocksKept++;
                        }
                        catch (Exception ex)
                        {
                            log.AppendLine($"  - Row {rn.Text.Trim()} KEEP but PACK ERROR: {ex}");
                        }
                    }

                    if (debugCanvas != null)
                        DrawDebugRect(debugCanvas, rect, keep);

                    log.AppendLine($"  - Row {rn.Text.Trim()} yTop={yTop:0.#} yBottom={yBottom:0.#} {(keep ? "KEEP" : "SKIP")}");
                }

                log.AppendLine();
            }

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

            return new FilterResult(totalPages, blocksFound, blocksKept, blocksFailedStructure);
        }

        // -------------- Structure helpers --------------

        private static bool TryGetOuterTableBorders(
            List<Seg> segs,
            float contentLeft, float contentRight,
            float contentBottom, float contentTop,
            out float xLeftOuter,
            out float xRightOuter,
            out string fail)
        {
            xLeftOuter = xRightOuter = 0;
            fail = "";

            float contentHeight = contentTop - contentBottom;
            float minLen = contentHeight * MinOuterVertLenRatio;

            var candidates = segs
                .Where(s => s.IsVertical(VX_Tol))
                .Where(s => s.Length >= minLen)
                .Where(s => s.X1 >= contentLeft && s.X1 <= contentRight)
                .ToList();

            if (candidates.Count == 0)
            {
                fail = $"No long vertical borders found (minLen={minLen:0.#}).";
                return false;
            }

            xLeftOuter = candidates.Min(s => s.X1);
            xRightOuter = candidates.Max(s => s.X1);

            if (xRightOuter <= xLeftOuter + 50)
            {
                fail = $"Outer borders too close: xLeft={xLeftOuter:0.#}, xRight={xRightOuter:0.#}";
                return false;
            }

            return true;
        }

        private static List<float> GetHorizontalSeparators(
            List<Seg> segs,
            float xLeft,
            float xRight,
            float contentBottom,
            float contentTop)
        {
            float width = xRight - xLeft;
            float minSepLen = width * MinSeparatorWidthRatio;

            var yVals = segs
                .Where(s => s.IsHorizontal(HY_Tol))
                .Where(s => s.Length >= minSepLen)
                .Where(s => s.Y1 >= contentBottom && s.Y1 <= contentTop)
                .Where(s => s.XMin <= xLeft + 5 && s.XMax >= xRight - 5) // spans across table
                .Select(s => s.Y1)
                .OrderByDescending(y => y)
                .ToList();

            // Deduplicate close Ys (multiple segments on same line)
            var merged = new List<float>();
            foreach (var y in yVals)
            {
                if (merged.Count == 0 || Math.Abs(merged[^1] - y) > 1.0f)
                    merged.Add(y);
            }
            return merged;
        }

        private static float? FindNearestSeparatorAbove(List<float> separatorsDesc, float y, float maxGap)
        {
            // separators are sorted DESC by Y
            foreach (var s in separatorsDesc)
            {
                if (s > y && (s - y) <= maxGap)
                    return s;
                if (s <= y) break; // since descending, no more above
            }
            return null;
        }

        private static float? FindNearestSeparatorBelow(List<float> separatorsDesc, float y, float maxGap)
        {
            foreach (var s in separatorsDesc)
            {
                if (s < y && (y - s) <= maxGap)
                    return s;
            }
            return null;
        }

        // -------------- Matching --------------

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

        // -------------- Output packing (full page, no split) --------------

        private static void PackBlockOntoOutput(
            PdfDocument src,
            PdfDocument dest,
            int srcPageNum,
            PDFRect rect,
            PdfPage srcPageForBoxes,
            ref PdfPage? outPage,
            ref float cursorY)
        {
            if (outPage == null)
            {
                outPage = CreateOutputPageLikeSource(dest, srcPageForBoxes);
                cursorY = outPage.GetPageSizeWithRotation().GetTop() - OutMarginTop;
            }

            var outSize = outPage.GetPageSizeWithRotation();
            float blockH = rect.GetHeight();

            if (cursorY - blockH < outSize.GetBottom() + OutMarginBottom)
            {
                outPage = CreateOutputPageLikeSource(dest, srcPageForBoxes);
                cursorY = outPage.GetPageSizeWithRotation().GetTop() - OutMarginTop;
            }

            float destX = outSize.GetLeft() + OutMarginLeft;
            float destY = cursorY - blockH;

            DrawRectOntoPage(src, dest, srcPageNum, rect, outPage, destX, destY);

            cursorY = destY - OutBlockGap;
        }

        private static PdfPage CreateOutputPageLikeSource(PdfDocument dest, PdfPage srcPage)
        {
            var psRect = srcPage.GetPageSizeWithRotation();
            var outPage = dest.AddNewPage(new PageSize(psRect));
            outPage.SetRotation(srcPage.GetRotation());

            var crop = srcPage.GetCropBox();
            if (crop != null) outPage.SetCropBox(crop);

            var trim = srcPage.GetTrimBox();
            if (trim != null) outPage.SetTrimBox(trim);

            var bleed = srcPage.GetBleedBox();
            if (bleed != null) outPage.SetBleedBox(bleed);

            var art = srcPage.GetArtBox();
            if (art != null) outPage.SetArtBox(art);

            return outPage;
        }

        private static void DrawRectOntoPage(
            PdfDocument src,
            PdfDocument dest,
            int srcPageNum,
            PDFRect rect,
            PdfPage destPage,
            float destX,
            float destY)
        {
            var form = src.GetPage(srcPageNum).CopyAsFormXObject(dest);
            var canvas = new PdfCanvas(destPage);

            canvas.SaveState();

            canvas.Rectangle(destX, destY, rect.GetWidth(), rect.GetHeight());
            canvas.Clip();
            canvas.EndPath();

            canvas.AddXObjectAt(form, destX - rect.GetX(), destY - rect.GetY());

            canvas.RestoreState();
        }

        // -------------- Debug helpers --------------

        private static PdfPage CopyFullPageToDebug(PdfDocument src, PdfDocument debugDoc, int srcPageNum)
        {
            var srcPage = src.GetPage(srcPageNum);
            var pageSize = srcPage.GetPageSizeWithRotation();

            var dbgPage = debugDoc.AddNewPage(new PageSize(pageSize.GetWidth(), pageSize.GetHeight()));
            dbgPage.SetRotation(srcPage.GetRotation());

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

        // -------------- Text + Path Collection --------------

        private sealed class PageCollector : IEventListener
        {
            public List<TextChunk> TextChunks { get; } = new();
            public List<Seg> PathSegments { get; } = new();

            public void EventOccurred(IEventData data, EventType type)
            {
                if (type == EventType.RENDER_TEXT)
                {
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

                    h = Math.Max(h, 10f);
                    if (w < 1f) w = txt.Length * 4f;

                    // Make bounds slightly taller to reduce glyph clipping
                    TextChunks.Add(new TextChunk(txt, x, y - 2f, w, h + 4f));
                    return;
                }

                if (type == EventType.RENDER_PATH)
                {
                    var pri = (PathRenderInfo)data;
                    if ((pri.GetOperation() & PathRenderInfo.STROKE) == 0) return;

                    var path = pri.GetPath();
                    if (path == null) return;

                    var ctm = pri.GetCtm();
                    foreach (var s in PathToSegments(path, ctm))
                        PathSegments.Add(s);

                    return;
                }
            }

            public ICollection<EventType> GetSupportedEvents()
                => new HashSet<EventType> { EventType.RENDER_TEXT, EventType.RENDER_PATH };
        }

        private static IEnumerable<Seg> PathToSegments(iText.Kernel.Geom.Path path, Matrix ctm)
        {
            var subs = path.GetSubpaths();
            if (subs == null) yield break;

            foreach (var sp in subs)
            {
                var segs = sp.GetSegments();
                if (segs == null) continue;

                foreach (var seg in segs)
                {
                    if (seg is iText.Kernel.Geom.Line line)
                    {
                        var pts = line.GetBasePoints();
                        if (pts == null || pts.Count < 2) continue;

                        var p1 = TransformPoint(pts[0], ctm);
                        var p2 = TransformPoint(pts[1], ctm);

                        yield return new Seg(p1.x, p1.y, p2.x, p2.y);
                    }
                }
            }
        }

        private static (float x, float y) TransformPoint(iText.Kernel.Geom.Point pt, Matrix m)
        {
            float x = (float)pt.GetX();
            float y = (float)pt.GetY();

            float a = m.Get(Matrix.I11);
            float b = m.Get(Matrix.I12);
            float c = m.Get(Matrix.I21);
            float d = m.Get(Matrix.I22);
            float e = m.Get(Matrix.I31);
            float f = m.Get(Matrix.I32);

            float nx = a * x + c * y + e;
            float ny = b * x + d * y + f;

            return (nx, ny);
        }

        private readonly record struct Seg(float X1, float Y1, float X2, float Y2)
        {
            public float XMin => Math.Min(X1, X2);
            public float XMax => Math.Max(X1, X2);
            public float YMin => Math.Min(Y1, Y2);
            public float YMax => Math.Max(Y1, Y2);
            public float Length => (float)Math.Sqrt((X2 - X1) * (X2 - X1) + (Y2 - Y1) * (Y2 - Y1));

            public bool IsVertical(float tol) => Math.Abs(X2 - X1) <= tol && Math.Abs(Y2 - Y1) > tol;
            public bool IsHorizontal(float tol) => Math.Abs(Y2 - Y1) <= tol && Math.Abs(X2 - X1) > tol;
        }

        private readonly record struct TextChunk(string Text, float X, float Y, float W, float H)
        {
            public float MidX => X + W / 2f;
            public float MidY => Y + H / 2f;
        }

        // -------------- Text line building / rect extraction --------------

        private sealed record TextLine(string Text, float Y, float MinX, float MaxX, PDFRect Bounds);

        private static List<TextLine> BuildLines(List<TextChunk> chunks)
        {
            const float mergeY = 2.0f;
            var grouped = new List<List<TextChunk>>();

            foreach (var c in chunks.OrderByDescending(c => c.MidY).ThenBy(c => c.X))
            {
                var g = grouped.FirstOrDefault(gp => Math.Abs(gp[0].MidY - c.MidY) <= mergeY);
                if (g == null) grouped.Add(new List<TextChunk> { c });
                else g.Add(c);
            }

            var lines = new List<TextLine>();
            foreach (var g in grouped)
            {
                var ordered = g.OrderBy(x => x.X).ToList();
                string text = string.Join(" ", ordered.Select(x => x.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
                text = Regex.Replace(text.Trim(), @"\s+", " ");

                float y = ordered.Average(x => x.MidY);
                float minX = ordered.Min(x => x.X);
                float maxX = ordered.Max(x => x.X + x.W);

                float minY = ordered.Min(x => x.Y);
                float maxY = ordered.Max(x => x.Y + x.H);

                var bounds = new PDFRect(minX, minY, maxX - minX, maxY - minY);
                lines.Add(new TextLine(text, y, minX, maxX, bounds));
            }

            return lines.OrderByDescending(l => l.Y).ThenBy(l => l.MinX).ToList();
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
