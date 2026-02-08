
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
        // ----------------- Result -----------------
        public record FilterResult(int PdfPagesScanned, int BlocksFound, int BlocksKept, int BlocksFailedStructure);

        // ----------------- Tunables -----------------
        private const float HeaderCutoffFromTop = 90f;        // ignore top summary
        private const float FooterCutoffFromBottom = 45f;     // ignore footer "15/23"
        private const float RightCutoffWidth = 0f;            // keep full width

        // Output packing (full page, no splitting)
        private const float OutMarginLeft = 0f;
        private const float OutMarginTop = 10f;
        private const float OutMarginBottom = 10f;
        private const float OutBlockGap = 12f;

        // Vector line detection tolerances
        private const float VX_Tol = 1.5f;     // vertical: |dx| <= tol
        private const float HY_Tol = 1.5f;     // horizontal: |dy| <= tol
        private const float MinVertLen = 12f;
        private const float MinHorzLen = 20f;

        // Border padding
        private const float BorderPadX = 2.0f;
        private const float BorderPadY = 2.0f;

        // Left border: number is next to the LEFT FURTHEST bar -> search bars close to the number and take MIN X
        private const float LeftBorderMaxGapFromNumber = 50f; // how far left we allow the bar from number

        // Right border: choose furthest-right bar, but must be at least this wide from left bar
        private const float MinBoxWidth = 150f;

        // Regex rules (same as before)
        private static readonly Regex BlockNoRegex = new(@"^\d{1,4}$", RegexOptions.Compiled);
        private static readonly Regex ItemRowRegex = new(
            @"^(?<sku>\S+)\s+.+?\s+(?<qty>\d+(?:\.\d+)?)\s*$",
            RegexOptions.Compiled);

        // ----------------- Public API -----------------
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
            PdfWriter? dbgWriter = null;
            FileStream? dbgStream = null;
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

                // Collect vectors + text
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

                var textChunks = collector.TextChunks;
                var segments = collector.PathSegments;

                if (segments.Count == 0)
                    log.AppendLine($"[Page {p}] WARNING: No vector path segments detected (borders may be raster images).");

                var lines = BuildLines(textChunks);

                // digit-only numbers inside content area
                var rowNums = textChunks
                    .Where(c => BlockNoRegex.IsMatch(c.Text.Trim()))
                    .Where(c => c.MidY <= contentTop && c.MidY >= contentBottom)
                    .OrderByDescending(c => c.MidY)
                    .ToList();

                log.AppendLine($"[Page {p}] RowNumCandidates={rowNums.Count}, PathSegments={segments.Count}");

                // Debug overlay
                PdfPage? debugPage = null;
                PdfCanvas? debugCanvas = null;
                if (debugDoc != null)
                {
                    debugPage = CopyFullPageToDebug(src, debugDoc, p);
                    debugCanvas = new PdfCanvas(debugPage);
                }

                // For each number: find xLeft,xRight,yTop
                var tops = new List<RowTopInfo>();

                foreach (var rn in rowNums)
                {
                    if (TryFindLeftRightAndTop(
                        rn,
                        segments,
                        contentLeft, contentRight,
                        contentBottom, contentTop,
                        out float xLeft, out float xRight, out float yTop,
                        out string reason))
                    {
                        tops.Add(new RowTopInfo(rn, xLeft, xRight, yTop));
                    }
                    else
                    {
                        blocksFailedStructure++;
                        log.AppendLine($"  - Row {rn.Text.Trim()} FAIL: {reason}");
                        if (debugCanvas != null)
                        {
                            // mark the number location
                            DrawDebugRect(debugCanvas, new PDFRectangle(rn.X - 2, rn.Y - 2, rn.W + 4, rn.H + 4), keep: false);
                        }
                    }
                }

                // Sort by yTop descending (top to bottom)
                tops = tops.OrderByDescending(t => t.TopY).ToList();

                for (int i = 0; i < tops.Count; i++)
                {
                    var info = tops[i];

                    float yTop = info.TopY;
                    float yBottom;

                    if (i < tops.Count - 1)
                    {
                        yBottom = tops[i + 1].TopY; // bottom is next top
                    }
                    else
                    {
                        // last block: find bottom border below, else contentBottom
                        yBottom = FindBottomBorderBelow(info.RowNum, segments, info.LeftX, info.RightX, contentBottom) ?? contentBottom;
                    }

                    // Ensure ordering
                    if (yTop <= yBottom + 2) continue;

                    float left = Math.Max(contentLeft, info.LeftX - BorderPadX);
                    float right = Math.Min(contentRight, info.RightX + BorderPadX);
                    float top = Math.Min(contentTop, yTop + BorderPadY);
                    float bottom = Math.Max(contentBottom, yBottom - BorderPadY);

                    if (right <= left || top <= bottom) continue;

                    var rect = new PDFRectangle(left, bottom, right - left, top - bottom);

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
                            log.AppendLine($"  - Row {info.RowNum.Text.Trim()} KEEP but PACK ERROR: {ex}");
                        }
                    }

                    if (debugCanvas != null)
                        DrawDebugRect(debugCanvas, rect, keep);

                    log.AppendLine($"  - Row {info.RowNum.Text.Trim()} Rect=({rect.GetLeft():0.#},{rect.GetBottom():0.#},{rect.GetWidth():0.#},{rect.GetHeight():0.#}) {(keep ? "KEEP" : "SKIP")}");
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

        // Convenience non-debug
        public static FilterResult FilterBlocksKeepOriginalLayout(string inputPdfPath, string outputPdfPath, Action<int, int>? onProgress = null)
            => FilterBlocksKeepOriginalLayoutDebug(inputPdfPath, outputPdfPath, null, null, onProgress);

        // ----------------- Core: find borders -----------------

        private static bool TryFindLeftRightAndTop(
            TextChunk rn,
            List<Seg> segs,
            float contentLeft, float contentRight,
            float contentBottom, float contentTop,
            out float xLeft,
            out float xRight,
            out float yTop,
            out string failReason)
        {
            xLeft = xRight = yTop = 0;
            failReason = string.Empty;

            float yMid = rn.MidY;

            // vertical segments crossing yMid within content
            var vSegs = segs.Where(s =>
                s.IsVertical(VX_Tol) &&
                s.Length >= MinVertLen &&
                s.YMin <= yMid && s.YMax >= yMid &&
                s.X1 >= contentLeft && s.X1 <= contentRight &&
                s.YMax >= contentBottom && s.YMin <= contentTop
            ).ToList();

            if (vSegs.Count == 0)
            {
                failReason = "No vertical segments crossing row Y.";
                return false;
            }

            // Left candidates: bars to the left of number but not too far
            float maxLeftX = rn.X + 2f; // allow slight overlap
            float minLeftX = rn.X - LeftBorderMaxGapFromNumber;

            var leftCandidates = vSegs
                .Where(v => v.X1 <= maxLeftX && v.X1 >= minLeftX)
                .ToList();

            if (leftCandidates.Count == 0)
            {
                failReason = $"No left border within {LeftBorderMaxGapFromNumber}pt of number.";
                return false;
            }

            // number is next to LEFT FURTHEST bar => choose MIN X among candidates
            float xL = leftCandidates.Min(v => v.X1);

            // Right candidates: any vertical line sufficiently right of left border, choose furthest right
            var rightCandidates = vSegs
                .Where(v => v.X1 >= xL + MinBoxWidth)
                .ToList();

            if (rightCandidates.Count == 0)
            {
                failReason = $"No right border found with MinBoxWidth={MinBoxWidth}.";
                return false;
            }

            float xR = rightCandidates.Max(v => v.X1);

            // horizontal segments
            var hSegs = segs.Where(s =>
                s.IsHorizontal(HY_Tol) &&
                s.Length >= MinHorzLen &&
                s.Y1 <= contentTop && s.Y1 >= contentBottom
            ).ToList();

            if (hSegs.Count == 0)
            {
                failReason = "No horizontal segments found.";
                return false;
            }

            bool IntersectsSpan(Seg h)
            {
                // must overlap the box span
                return h.XMax >= xL + 5 && h.XMin <= xR - 5;
            }

            var topCandidates = hSegs
                .Where(h => h.Y1 > yMid && IntersectsSpan(h))
                .OrderBy(h => h.Y1) // nearest above
                .ToList();

            if (topCandidates.Count == 0)
            {
                failReason = "No top border above number.";
                return false;
            }

            xLeft = xL;
            xRight = xR;
            yTop = topCandidates[0].Y1;
            return true;
        }

        private static float? FindBottomBorderBelow(TextChunk rn, List<Seg> segs, float xLeft, float xRight, float contentBottom)
        {
            float yMid = rn.MidY;

            var hSegs = segs.Where(s =>
                s.IsHorizontal(HY_Tol) &&
                s.Length >= MinHorzLen &&
                s.Y1 < yMid &&
                s.Y1 >= contentBottom &&
                s.XMax >= xLeft + 5 && s.XMin <= xRight - 5
            ).OrderByDescending(s => s.Y1).ToList();

            return hSegs.Count > 0 ? hSegs[0].Y1 : (float?)null;
        }

        // ----------------- Match rules -----------------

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

        // ----------------- Output packing -----------------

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

        private static void DrawRectOntoPage(PdfDocument src, PdfDocument dest, int srcPageNum, PDFRectangle rect, PdfPage destPage, float destX, float destY)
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

        // ----------------- Debug helpers -----------------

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

        // ----------------- Text extraction (lines) -----------------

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

        // ----------------- Collector (text + path) -----------------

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

                    // Expand vertically slightly to reduce clipping risk
                    TextChunks.Add(new TextChunk(txt, x, y - 2f, w, h + 4f));
                    return;
                }

                if (type == EventType.RENDER_PATH)
                {
                    var pri = (PathRenderInfo)data;

                    // Only stroked paths are borders/lines
                    if ((pri.GetOperation() & PathRenderInfo.STROKE) == 0) return;

                    var path = pri.GetPath();
                    if (path == null) return;

                    var ctm = pri.GetCtm();
                    foreach (var seg in PathToSegments(path, ctm))
                        PathSegments.Add(seg);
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

        // ----------------- Data types -----------------

        private readonly record struct RowTopInfo(TextChunk RowNum, float LeftX, float RightX, float TopY);

        private readonly record struct TextChunk(string Text, float X, float Y, float W, float H)
        {
            public float MidX => X + W / 2f;
            public float MidY => Y + H / 2f;
        }

        private sealed record TextLine(string Text, float Y, float MinX, float MaxX, PDFRectangle Bounds);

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
    }
}
