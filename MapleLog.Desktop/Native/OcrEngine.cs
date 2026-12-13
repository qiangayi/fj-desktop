using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MapleLog.Desktop.Native;

/// <summary>
/// 原生 OCR 引擎（M3）：ONNX Runtime + DirectML 跑 PaddleOCR PP-OCRv6（与站点同源官方模型）。
///
/// 参数全部对照模型包 inference.yml：
///   检测 det：mean=[0.485,0.456,0.406] std=[0.229,0.224,0.225]
///             thresh=0.2  box_thresh=0.45  unclip_ratio=1.4
///   识别 rec：image_shape=[3,48,320]  mean=std=0.5  CTC 贪心解码
///   字典：来自 rec 的 inference.yml（18708 字符，与站点完全同源）
///
/// 输出与原站点 PaddleOCR worker 同形状：{ boxes, texts, scores }，下游计算无需改动。
/// </summary>
public sealed class OcrEngine : IDisposable
{
    private const string Detector = "PP-OCRv6_small_det.inference.onnx";
    private const string Recognizer = "PP-OCRv6_small_rec.inference.onnx";

    internal static bool HasModels(string directory) =>
        File.Exists(Path.Combine(directory, Detector)) && File.Exists(Path.Combine(directory, Recognizer));

    private const float DetThresh = 0.2f;
    private const float BoxThresh = 0.45f;
    private const float UnclipRatio = 1.4f;
    private const int MaxCandidates = 3000;
    private const int DetLimitSide = 960;
    private const int RecHeight = 48;
    private const int RecMaxWidth = 320;

    private readonly InferenceSession? _detSession;
    private readonly InferenceSession? _recSession;
    private readonly List<string> _charDict = new();
    private readonly string? _detInputName;
    private readonly string? _recInputName;

    public bool IsReady { get; }
    public string? LoadError { get; }
    public int DictSize => _charDict.Count;

    public OcrEngine(string modelDir)
    {
        try
        {
            var detOnnx = Path.Combine(modelDir, Detector);
            var recOnnx = Path.Combine(modelDir, Recognizer);
            var recYml = Path.Combine(modelDir, "PP-OCRv6_small_rec.inference.yml");

            if (!File.Exists(detOnnx)) throw new FileNotFoundException("缺少检测模型", detOnnx);
            if (!File.Exists(recOnnx)) throw new FileNotFoundException("缺少识别模型", recOnnx);

            _charDict = ParseCharDict(recYml);
            if (_charDict.Count == 0) throw new InvalidOperationException("字符字典为空");

            _detSession = CreateSession(detOnnx);
            _recSession = CreateSession(recOnnx);
            _detInputName = _detSession.InputMetadata.Keys.First();
            _recInputName = _recSession.InputMetadata.Keys.First();
            IsReady = true;        }
        catch (Exception ex)
        {
            LoadError = ex.Message;
        }
    }

    private static InferenceSession CreateSession(string path)
    {
        using var opts = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        try { opts.AppendExecutionProvider_DML(0); } catch { /* 无 GPU 时回落 CPU */ }
        return new InferenceSession(path, opts);
    }

    /// <summary>识别结果条目，字段名与站点 worker 输出保持一致。</summary>
    public sealed record OcrItem(float[] Box, string Text, float Score);

    /// <summary>对整张图做检测+识别，返回与站点同形状的结果。</summary>
    public List<OcrItem> Recognize(Bitmap bmp)
    {
        if (!IsReady) return new List<OcrItem>();

        var boxes = DetectText(bmp);
        return RecognizeBatch(bmp, boxes);
    }

    // ==================== 检测 ====================
    private List<Rectangle> DetectText(Bitmap bmp)
    {
        var ratio = Math.Min(1.0, (double)DetLimitSide / Math.Max(bmp.Width, bmp.Height));
        var resizeW = Math.Max(32, (int)Math.Round(bmp.Width * ratio / 32.0) * 32);
        var resizeH = Math.Max(32, (int)Math.Round(bmp.Height * ratio / 32.0) * 32);

        const float M0 = 0.485f, M1 = 0.456f, M2 = 0.406f;
        const float S0 = 0.229f, S1 = 0.224f, S2 = 0.225f;

        var tensor = new DenseTensor<float>(new[] { 1, 3, resizeH, resizeW });
        var input = tensor.Buffer.Span;
        var inputPlaneSize = resizeH * resizeW;
        using (var resized = new Bitmap(resizeW, resizeH, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(bmp, new Rectangle(0, 0, resizeW, resizeH));
            }

            var data = resized.LockBits(new Rectangle(0, 0, resizeW, resizeH), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                unsafe
                {
                    var p = (byte*)data.Scan0;
                    for (var y = 0; y < resizeH; y++)
                    {
                        var row = p + y * data.Stride;
                        for (var x = 0; x < resizeW; x++)
                        {
                            var b = row[x * 3] / 255f;
                            var g2 = row[x * 3 + 1] / 255f;
                            var r = row[x * 3 + 2] / 255f;
                            var index = y * resizeW + x;
                            input[index] = (r - M0) / S0;
                            input[inputPlaneSize + index] = (g2 - M1) / S1;
                            input[2 * inputPlaneSize + index] = (b - M2) / S2;
                        }
                    }
                }
            }
            finally { resized.UnlockBits(data); }
        }

        using var outs = _detSession!.Run(new[] { NamedOnnxValue.CreateFromTensor(_detInputName!, tensor) });
        var probTensor = outs.First().AsTensor<float>();
        var dims = probTensor.Dimensions;
        var outH = dims[^2];
        var outW = dims[^1];
        ReadOnlySpan<float> flat = probTensor is DenseTensor<float> dense
            ? dense.Buffer.Span
            : probTensor.ToArray();
        var planeSize = outW * outH;
        var offset = flat.Length - planeSize;

        var bin = new bool[planeSize];
        for (var i = 0; i < planeSize; i++) bin[i] = flat[offset + i] > DetThresh;

        var rects = new List<Rectangle>();
        var visited = new bool[planeSize];
        var queue = new Queue<int>();

        for (var y0 = 0; y0 < outH && rects.Count < MaxCandidates; y0++)
        {
            for (var x0 = 0; x0 < outW; x0++)
            {
                var idx0 = y0 * outW + x0;
                if (!bin[idx0] || visited[idx0]) continue;

                int minX = x0, maxX = x0, minY = y0, maxY = y0, area = 0;
                double scoreSum = 0;
                queue.Clear();
                queue.Enqueue(idx0);
                visited[idx0] = true;

                while (queue.Count > 0)
                {
                    var cur = queue.Dequeue();
                    var cy = cur / outW;
                    var cx = cur % outW;
                    area++;
                    scoreSum += flat[offset + cur];
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    for (var dy = -1; dy <= 1; dy++)
                    {
                        var ny = cy + dy;
                        if (ny < 0 || ny >= outH) continue;
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            var nx = cx + dx;
                            if (nx < 0 || nx >= outW) continue;
                            var ni = ny * outW + nx;
                            if (bin[ni] && !visited[ni]) { visited[ni] = true; queue.Enqueue(ni); }
                        }
                    }
                }

                if (area < 10) continue;
                if (scoreSum / area < BoxThresh) continue;

                var w = maxX - minX + 1;
                var h = maxY - minY + 1;
                var perimeter = 2.0 * (w + h);
                var expand = perimeter > 0 ? (area * UnclipRatio) / perimeter : 0;

                var sx = (double)bmp.Width / outW;
                var sy = (double)bmp.Height / outH;
                var rx = (int)Math.Round((minX - expand) * sx);
                var ry = (int)Math.Round((minY - expand) * sy);
                var rw = (int)Math.Round((w + expand * 2) * sx);
                var rh = (int)Math.Round((h + expand * 2) * sy);

                rx = Math.Max(0, rx); ry = Math.Max(0, ry);
                if (rx >= bmp.Width || ry >= bmp.Height) continue;
                rw = Math.Min(bmp.Width - rx, rw);
                rh = Math.Min(bmp.Height - ry, rh);
                if (rw < 6 || rh < 6) continue;

                rects.Add(new Rectangle(rx, ry, rw, rh));
            }
        }

        return rects;
    }

    // ==================== 识别（批处理）====================
    private List<OcrItem> RecognizeBatch(Bitmap src, List<Rectangle> boxes)
    {
        var items = new List<OcrItem>();
        if (boxes.Count == 0) return items;

        var crops = new List<(Rectangle Box, float[] Pixels, int W)>();
        foreach (var box in boxes)
        {
            var (pixels, w) = CropResize(src, box);
            if (pixels != null) crops.Add((box, pixels, w));
        }
        if (crops.Count == 0) return items;

        var batchW = crops.Max(c => c.W);
        var batchN = crops.Count;
        var tensor = new DenseTensor<float>(new[] { batchN, 3, RecHeight, batchW });
        var input = tensor.Buffer.Span;
        var planeSize = RecHeight * batchW;

        for (var n = 0; n < batchN; n++)
        {
            var (_, px, w) = crops[n];
            var batchOffset = n * 3 * planeSize;
            for (var y = 0; y < RecHeight; y++)
            {
                for (var x = 0; x < batchW; x++)
                {
                    var srcX = Math.Min(x, w - 1);
                    var i = (y * w + srcX) * 3;
                    var index = batchOffset + y * batchW + x;
                    input[index] = (px[i] - 0.5f) / 0.5f;
                    input[index + planeSize] = (px[i + 1] - 0.5f) / 0.5f;
                    input[index + 2 * planeSize] = (px[i + 2] - 0.5f) / 0.5f;
                }
            }
        }

        using var outs = _recSession!.Run(new[] { NamedOnnxValue.CreateFromTensor(_recInputName!, tensor) });
        var o = outs.First().AsTensor<float>();
        var dims = o.Dimensions;
        var steps = dims[^2];
        var classes = dims[^1];
        ReadOnlySpan<float> flat = o is DenseTensor<float> dense
            ? dense.Buffer.Span
            : o.ToArray();

        for (var n = 0; n < batchN; n++)
        {
            var sb = new StringBuilder();
            var scores = new List<float>();
            var prev = -1;
            var baseN = n * steps * classes;

            for (var t = 0; t < steps; t++)
            {
                var b = baseN + t * classes;
                var best = 0;
                var bestP = flat[b];
                for (var c = 1; c < classes; c++)
                {
                    var p = flat[b + c];
                    if (p > bestP) { bestP = p; best = c; }
                }
                if (best != 0 && best != prev)
                {
                    var ci = best - 1;
                    if (ci >= 0 && ci < _charDict.Count) sb.Append(_charDict[ci]);
                    scores.Add(bestP);
                }
                prev = best;
            }

            var text = sb.ToString();
            if (text.Length == 0) continue;
            var score = scores.Count > 0 ? scores.Average() : 0f;
            var box = crops[n].Box;
            items.Add(new OcrItem(
                new[] { (float)box.Left, (float)box.Top, (float)box.Right, (float)box.Bottom },
                text, score));
        }

        return items;
    }

    private static (float[]? Pixels, int W) CropResize(Bitmap src, Rectangle box)
    {
        var pad = Math.Max(1, box.Height / 8);
        var left = Math.Max(0, box.Left - pad);
        var top = Math.Max(0, box.Top - pad);
        var right = Math.Min(src.Width, box.Right + pad);
        var bottom = Math.Min(src.Height, box.Bottom + pad);
        if (right - left < 3 || bottom - top < 3) return (null, 0);

        var ratio = (double)(right - left) / (bottom - top);
        var targetW = Math.Min(RecMaxWidth, Math.Max(8, (int)Math.Round(RecHeight * ratio)));

        using var scaled = new Bitmap(targetW, RecHeight, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(scaled))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(src, new Rectangle(0, 0, targetW, RecHeight),
                new Rectangle(left, top, right - left, bottom - top), GraphicsUnit.Pixel);
        }

        var data = scaled.LockBits(new Rectangle(0, 0, targetW, RecHeight), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var pixels = new float[targetW * RecHeight * 3];
            unsafe
            {
                var p = (byte*)data.Scan0;
                for (var y = 0; y < RecHeight; y++)
                {
                    var row = p + y * data.Stride;
                    for (var x = 0; x < targetW; x++)
                    {
                        var i = (y * targetW + x) * 3;
                        pixels[i] = row[x * 3 + 2] / 255f;
                        pixels[i + 1] = row[x * 3 + 1] / 255f;
                        pixels[i + 2] = row[x * 3] / 255f;
                    }
                }
            }
            return (pixels, targetW);
        }
        finally { scaled.UnlockBits(data); }
    }

    internal static List<string> ReadBrowserCharDict(string modelDir)
    {
        var dict = ParseCharDict(Path.Combine(modelDir, "PP-OCRv6_small_rec.inference.yml"), preserveUnicodeWhitespace: true);
        if (dict.Count == 18708) dict.Add(" ");
        return dict;
    }

    private static List<string> ParseCharDict(string ymlPath, bool preserveUnicodeWhitespace = false)
    {
        var list = new List<string>();
        if (!File.Exists(ymlPath)) return list;

        var lines = File.ReadAllLines(ymlPath);
        var inDict = false;
        foreach (var line in lines)
        {
            if (!inDict)
            {
                if (line.Trim() == "character_dict:") inDict = true;
                continue;
            }
            var m = Regex.Match(line, @"^\s{2}-\s(.*)$");
            if (!m.Success) break;
            var raw = m.Groups[1].Value;
            var v = preserveUnicodeWhitespace ? raw.Trim(' ', '\t') : raw.Trim();
            if (v.Length >= 2 && ((v[0] == '\'' && v[^1] == '\'') || (v[0] == '"' && v[^1] == '"')))
                v = v.Substring(1, v.Length - 2).Replace("''", "'");
            list.Add(v);
        }
        return list;
    }

    public void Dispose()
    {
        _detSession?.Dispose();
        _recSession?.Dispose();
    }
}
