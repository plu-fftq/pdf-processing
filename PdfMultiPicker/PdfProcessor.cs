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

using PDFRectangle = iText.Kernel.Geom.Rectangle;
using IOPath = System.IO.Path;
namespace PdfMultiPicker
{
    public static class PdfProcessor
    {
        public record FilterResult(int PdfPagesScanned, int BlocksFound, int BlocksKept, int BlocksFailedStructure);

        // ---------- ignore header/footer ----------
        private const float HeaderCutoffFromTop = 90f;
        private const float FooterCutoffFromBottom = 45f;

        // keep full width
        private const float RightCutoffWidth = 0f;

        // ---------- output packing (full page) ----------
        private const float OutMarginLeft = 0f;
        private const float OutMarginTop = 10f;
        private const float OutMarginBottom = 10f;
        private const float OutBlockGap = 12f;

        // ---------- detection tolerances ----------
        private const float VX_Tol = 1.5f;          // |dx| <= tol => vertical-ish
        private const float HY_Tol = 1.5f;          // |dy| <= tol => horizontal-ish
        private const float MinSegLen = 8f;         // ignore tiny strokes

        // Grouping tolerance when merging broken segments that belong to one border line
        private const float GroupXTol = 2.0f;       // group vertical lines by X
        private const float GroupYTol = 2.0f;       // group horizontal lines by Y

        // allow small gaps when merging line fragments
        private const float MergeGapTol = 6f;

        // Horizontal separator must span this fraction of (xRight-xLeft)
        private const float MinSeparatorSpanRatio = 0.80f;

        // Border padding
        private const float BorderPadX = 2.0f;
        private const float BorderPadY = 2.0f;

        // Row number recognition
        private static readonly Regex BlockNoRegex = new(@"^\d{1,4}$", RegexOptions.Compiled);

        // Item row: SKU + ... + QTY
        private static readonly Regex ItemRowRegex = new(
            @"^(?<sku>\S+)\s+.+?\s+(?<qty>\d+(?:\.\d+)?)\s*$",
            RegexOptions.Compiled);

        // ---------- Public entry points ----------
        public static FilterResult FilterBlocksKeepOriginalLayout(string inputPdfPath, string outputPdfPath, Action<int, int>? onProgress = null)
            => FilterBlocksKeepOriginalLayoutDebug(inputPdfPath, outputPdfPath, null, null, onProgress);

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
            using var outWriter = new PdfWriter(outStream);
            using var dest = new PdfDocument(outWriter);

            PdfDocument? dbgDoc = null;
            FileStream? dbgStream = null;
            PdfWriter? dbgWriter = null;
            if (!string.IsNullOrWhiteSpace(debugPdfPath))
            {
                Directory.CreateDirectory(IOPath.GetDirectoryName(debugPdfPath!)!);
                dbgStream = new FileStream(debugPdfPath!, FileMode.Create, FileAccess.Write, FileShare.None);
                dbgWriter = new PdfWriter(dbgStream);
                dbgDoc = new PdfDocument(dbgWriter);
            }

            var log = new StringBuilder();

            int totalPages = src.GetNumberOfPages();
            int blocksFound = 0, blocksKept = 0, blocksFailed = 0;

            PdfPage? outPage = null;
            float cursorY = 0f;

            for (int p = 1; p <= totalPages; p++)
            {
                onProgress?.Invoke(p, totalPages);

                var page = src.GetPage(p);
                var pageRect = page.GetPageSizeWithRotation();

                float contentTop = pageRect.GetTop() - HeaderCutoffFromTop;
                float contentBottom = pageRect.GetBottom() + FooterCutoffFromBottom;
                float contentLeft = pageRect.GetLeft();
                float contentRight = pageRect.GetRight() - RightCutoffWidth;

                var collector = new PageCollector();
                try
                {
                    new PdfCanvasProcessor(collector).ProcessPageContent(page);
                }
                catch (Exception ex)
                {
                    log.AppendLine($"[Page {p}] ERROR ProcessPageContent: {ex}");
                    if (dbgDoc != null) CopyFullPageToDebug(src, dbgDoc, p);
                    continue;
                }

                var chunks = collector.TextChunks;
                var segs = collector.Segments;

                var lines = BuildLines(chunks);

                // row number candidates
                var rowNums = chunks
                    .Where(c => BlockNoRegex.IsMatch(c.Text.Trim()))
                    .Where(c => c.MidY <= contentTop && c.MidY >= contentBottom)
                    .OrderByDescending(c => c.MidY)
                    .ToList();

                // Build merged outer borders from vertical segments
                if (!TryGetOuterBorders(segs, contentLeft, contentRight, contentBottom, contentTop,
                        out float xLeftBorder, out float xRightBorder, out string borderFail))
                {
                    log.AppendLine($"[Page {p}] Detected blocks: 0 (FAIL: {borderFail})");
                    log.AppendLine($"[Page {p}] Kept blocks: 0");
                    log.AppendLine();
                    if (dbgDoc != null) CopyFullPageToDebug(src, dbgDoc, p);
                    continue;
                }

                float tableWidth = xRightBorder - xLeftBorder;
                if (tableWidth <= 0)
                {
                    log.AppendLine($"[Page {p}] Detected blocks: 0 (FAIL: invalid tableWidth)");
                    log.AppendLine($"[Page {p}] Kept blocks: 0");
                    log.AppendLine();
                    if (dbgDoc != null) CopyFullPageToDebug(src, dbgDoc, p);
                    continue;
                }

                // Build merged horizontal lines
                var mergedH = MergeHorizontalLines(segs, xLeftBorder, xRightBorder, contentBottom, contentTop);

                // For each row number find the nearest "full width" horizontal separator above it
                var tops = new List<(TextChunk rn, float yTop)>();
                foreach (var rn in rowNums)
                {
                    float yCandidate = FindNearestSeparatorAbove(mergedH, rn.YTop, xLeftBorder, xRightBorder, tableWidth);
                    if (float.IsNaN(yCandidate))
                    {
                        blocksFailed++;
                        continue;
                    }
                    tops.Add((rn, yCandidate));
                }

                // Sort by yTop descending and de-duplicate near-identical tops
                tops = tops.OrderByDescending(t => t.yTop).ToList();
                var uniqTops = new List<(TextChunk rn, float yTop)>();
                foreach (var t in tops)
                {
                    if (uniqTops.Count == 0 || Math.Abs(uniqTops[^1].yTop - t.yTop) > 1.5f)
                        uniqTops.Add(t);
                }
                tops = uniqTops;

                // Debug page
                PdfPage? dbgPage = null;
                PdfCanvas? dbgCanvas = null;
                if (dbgDoc != null)
                {
                    dbgPage = CopyFullPageToDebug(src, dbgDoc, p);
                    dbgCanvas = new PdfCanvas(dbgPage);
                }

                int pageFound = 0, pageKept = 0;

                // build blocks by chaining
                for (int i = 0; i < tops.Count; i++)
                {
                    float yTop = tops[i].yTop;
                    float yBottom = (i < tops.Count - 1) ? tops[i + 1].yTop : FindNearestSeparatorBelow(mergedH, tops[i].rn.YBottom, xLeftBorder, xRightBorder, tableWidth, contentBottom);

                    if (float.IsNaN(yBottom)) yBottom = contentBottom;

                    // Ensure top > bottom
                    if (yTop <= yBottom + 2) continue;

                    var rect = new PDFRectangle(
                        Math.Max(contentLeft, xLeftBorder - BorderPadX),
                        Math.Max(contentBottom, yBottom - BorderPadY),
                        Math.Min(contentRight, xRightBorder + BorderPadX) - Math.Max(contentLeft, xLeftBorder - BorderPadX),
                        Math.Min(contentTop, yTop + BorderPadY) - Math.Max(contentBottom, yBottom - BorderPadY));

                    if (rect.GetWidth() <= 0 || rect.GetHeight() <= 0) continue;

                    pageFound++;
                    blocksFound++;

                    string blockText = ExtractTextInRect(lines, rect);
                    bool keep = BlockMatches(blockText);

                    if (keep)
                    {
                        PackBlockOntoOutput(src, dest, p, rect, page, ref outPage, ref cursorY);
                        pageKept++;
                        blocksKept++;
                    }

                    if (dbgCanvas != null) DrawDebugRect(dbgCanvas, rect, keep);
                }

                log.AppendLine($"[Page {p}] OuterBorders: xLeft={xLeftBorder:0.#} xRight={xRightBorder:0.#} mergedH={mergedH.Count} rowNums={rowNums.Count} tops={tops.Count}");
                log.AppendLine($"[Page {p}] Detected blocks: {pageFound}");
                log.AppendLine($"[Page {p}] Kept blocks: {pageKept}");
                log.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(debugLogPath))
            {
                Directory.CreateDirectory(IOPath.GetDirectoryName(debugLogPath!)!);
                File.WriteAllText(debugLogPath!, log.ToString(), Encoding.UTF8);
            }

            dbgDoc?.Close();
            dbgWriter?.Close();
            dbgStream?.Close();

            dest.Close();
            src.Close();

            return new FilterResult(totalPages, blocksFound, blocksKept, blocksFailed);
        }

        // ---------- Border utilities ----------

        private static bool TryGetOuterBorders(
            List<Seg> segs,
            float contentLeft, float contentRight,
            float contentBottom, float contentTop,
            out float xLeft,
            out float xRight,
            out string failReason)
        {
            xLeft = xRight = 0;
            failReason = "";

            // take all vertical-ish segments in content area
            var v = segs.Where(s =>
                s.IsVertical(VX_Tol) &&
                s.Length >= MinSegLen &&
                s.X >= contentLeft && s.X <= contentRight &&
                s.YMax >= contentBottom && s.YMin <= contentTop
            ).ToList();

            if (v.Count == 0)
            {
                failReason = "No vertical path segments.";
                return false;
            }

            // group by X (within tolerance) and merge y-intervals
            var groups = GroupByApproxX(v, GroupXTol);

            // compute "span" per group (merged union length)
            var spans = groups.Select(g =>
            {
                var merged = MergeIntervals(g.Select(s => (s.YMin, s.YMax)).ToList(), MergeGapTol);
                float span = merged.Sum(iv => iv.max - iv.min);
                float xmin = g.Min(s => s.X);
                float xmax = g.Max(s => s.X);
                float xavg = (xmin + xmax) / 2f;
                return (x: xavg, span);
            }).OrderBy(t => t.x).ToList();

            // choose furthest-left and furthest-right groups that have meaningful span
            // (avoid barcode strokes: require at least ~25% of content height)
            float minSpan = (contentTop - contentBottom) * 0.25f;

            var usable = spans.Where(s => s.span >= minSpan).ToList();
            if (usable.Count < 2)
            {
                // fallback: just take extreme x even if span smaller
                usable = spans;
            }

            xLeft = usable.Min(s => s.x);
            xRight = usable.Max(s => s.x);

            if (xRight <= xLeft + 50)
            {
                failReason = $"Outer borders too close: xLeft={xLeft:0.#} xRight={xRight:0.#}";
                return false;
            }

            return true;
        }

        private static List<(float y, float xMin, float xMax)> MergeHorizontalLines(
            List<Seg> segs,
            float xLeft, float xRight,
            float contentBottom, float contentTop)
        {
            var h = segs.Where(s =>
                s.IsHorizontal(HY_Tol) &&
                s.Length >= MinSegLen &&
                s.Y >= contentBottom && s.Y <= contentTop &&
                s.XMax >= xLeft + 2 && s.XMin <= xRight - 2
            ).ToList();

            // group by Y
            var groups = GroupByApproxY(h, GroupYTol);

            var merged = new List<(float y, float xMin, float xMax)>();
            foreach (var g in groups)
            {
                // merge x intervals
                var ivs = MergeIntervals(g.Select(s => (s.XMin, s.XMax)).ToList(), MergeGapTol);
                float xmin = ivs.Min(iv => iv.min);
                float xmax = ivs.Max(iv => iv.max);
                float yavg = g.Average(s => s.Y);
                merged.Add((yavg, xmin, xmax));
            }

            // sort by y descending
            return merged.OrderByDescending(m => m.y).ToList();
        }

        private static float FindNearestSeparatorAbove(
            List<(float y, float xMin, float xMax)> mergedH,
            float yRefTopOfNumber,
            float xLeft, float xRight,
            float tableWidth)
        {
            float minSpan = tableWidth * MinSeparatorSpanRatio;

            var cand = mergedH
                .Where(h => h.y > yRefTopOfNumber + 1)
                .Where(h => (h.xMax - h.xMin) >= minSpan)
                .OrderBy(h => h.y) // nearest above
                .FirstOrDefault();

            return cand == default ? float.NaN : cand.y;
        }

        private static float FindNearestSeparatorBelow(
            List<(float y, float xMin, float xMax)> mergedH,
            float yRefBottomOfNumber,
            float xLeft, float xRight,
            float tableWidth,
            float contentBottom)
        {
            float minSpan = tableWidth * MinSeparatorSpanRatio;

            var cands = mergedH
                .Where(h => h.y < yRefBottomOfNumber - 1)
                .Where(h => (h.xMax - h.xMin) >= minSpan)
                .OrderByDescending(h => h.y) // nearest below
                .ToList();

            if (cands.Count == 0) return float.NaN;
            return cands[0].y;
        }

        private static List<List<Seg>> GroupByApproxX(List<Seg> segs, float tol)
        {
            var sorted = segs.OrderBy(s => s.X).ToList();
            var groups = new List<List<Seg>>();
            foreach (var s in sorted)
            {
                if (groups.Count == 0 || Math.Abs(groups[^1][0].X - s.X) > tol)
                    groups.Add(new List<Seg> { s });
                else
                    groups[^1].Add(s);
            }
            return groups;
        }

        private static List<List<Seg>> GroupByApproxY(List<Seg> segs, float tol)
        {
            var sorted = segs.OrderByDescending(s => s.Y).ToList();
            var groups = new List<List<Seg>>();
            foreach (var s in sorted)
            {
                if (groups.Count == 0 || Math.Abs(groups[^1][0].Y - s.Y) > tol)
                    groups.Add(new List<Seg> { s });
                else
                    groups[^1].Add(s);
            }
            return groups;
        }

        private static List<(float min, float max)> MergeIntervals(List<(float min, float max)> intervals, float gapTol)
        {
            if (intervals.Count == 0) return new List<(float min, float max)>();

            var list = intervals
                .Select(iv => iv.min <= iv.max ? iv : (min: iv.max, max: iv.min))
                .OrderBy(iv => iv.min)
                .ToList();

            var merged = new List<(float min, float max)>();
            (float min, float max) cur = list[0];

            for (int i = 1; i < list.Count; i++)
            {
                var iv = list[i];
                if (iv.min <= cur.max + gapTol)
                {
                    cur.max = Math.Max(cur.max, iv.max);
                }
                else
                {
                    merged.Add(cur);
                    cur = iv;
                }
            }
            merged.Add(cur);
            return merged;
        }

        // ---------- Matching ----------
        private static bool BlockMatches(string blockText)
        {
            if (string.IsNullOrWhiteSpace(blockText)) return false;

            var normalizedLines = blockText
                .Replace("\r\n", "\n").Replace('\r', '\n')
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => Regex.Replace(l.Trim(), @"\s+", " "))
                .ToList();

            int skuRows = 0;
            bool qtyGt1 = false;

            foreach (var l in normalizedLines)
            {
                if (BlockNoRegex.IsMatch(l)) continue;

                var m = ItemRowRegex.Match(l);
                if (!m.Success) continue;

                skuRows++;

                if (decimal.TryParse(m.Groups["qty"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var qty))
                {
                    if (qty > 1m) qtyGt1 = true;
                }
            }

            return skuRows > 1 || qtyGt1;
        }

        // ---------- Output packing ----------
        private static void PackBlockOntoOutput(
            PdfDocument src,
            PdfDocument dest,
            int srcPageNum,
            PDFRectangle rect,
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
            PDFRectangle rect,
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

        // ---------- Debug ----------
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

        private static void DrawDebugRect(PdfCanvas canvas, PDFRectangle rect, bool keep)
        {
            canvas.SaveState();
            canvas.SetLineWidth(1.5f);
            canvas.SetStrokeColor(keep ? ColorConstants.GREEN : ColorConstants.RED);
            canvas.Rectangle(rect.GetX(), rect.GetY(), rect.GetWidth(), rect.GetHeight());
            canvas.Stroke();
            canvas.RestoreState();
        }

        // ---------- Text extraction ----------
        private sealed record TextLine(string Text, float Y, float MinX, float MaxX, PDFRectangle Bounds);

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

            return string.Join("\n", inside
                .OrderByDescending(l => l.Y)
                .ThenBy(l => l.MinX)
                .Select(l => l.Text));
        }

        // ---------- Collector ----------
        private sealed class PageCollector : IEventListener
        {
            public List<TextChunk> TextChunks { get; } = new();
            public List<Seg> Segments { get; } = new();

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
                    foreach (var seg in PathToSegments(path, ctm))
                    {
                        if (seg.Length >= MinSegLen)
                            Segments.Add(seg);
                    }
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

                foreach (var s in segs)
                {
                    if (s is iText.Kernel.Geom.Line line)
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

        // ---------- structs ----------
        private readonly record struct Seg(float X1, float Y1, float X2, float Y2)
        {
            public float X => (X1 + X2) / 2f;
            public float Y => (Y1 + Y2) / 2f;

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
            public float YTop => Y + H;
            public float YBottom => Y;
        }
    }
}
