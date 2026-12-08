using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace HDMICapture.Core.Astrometry;

/// <summary>
/// プレートソルブで分かった天体（名前と印）を、BGRA のフレームへ重ねる（プレビューと NDI 出力用）。
/// </summary>
/// <remarks>
/// - 流星検出には生のフレームを渡した後で重ねるので、検出や保存画像には写らない（呼び出し側の順番で保証する）。
/// - 解いたときの位置のまま描く（時間とともに星が動く分の追従はしない）。解き直すと更新される。
/// - 描画は <see cref="SetResult"/> のときに一度だけ行い、印と文字の周りの小さな範囲（パッチ）として持つ。
///   毎フレームの <see cref="ApplyToFrame"/> はパッチを合成するだけ（OpenCV で毎フレーム描くと 1080p で約 3ms かかった）。
/// - <see cref="ApplyToFrame"/> はキャプチャのスレッド、<see cref="SetResult"/>・<see cref="Enabled"/> は UI のスレッドから呼ぶ。
/// </remarks>
public sealed class SkyAnnotationOverlay
{
    /// <summary>フレーム上の矩形と、その範囲の画素（BGRA、色は不透明度を掛けた値＝premultiplied）。</summary>
    private sealed record Patch(int X, int Y, int Width, int Height, byte[] Pixels);
    private sealed record Layer(int Width, int Height, IReadOnlyList<Patch> Patches);

    private volatile Layer? _layer;
    private volatile bool _enabled = true;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public bool HasResult => _layer != null;

    public void Clear() => _layer = null;

    /// <param name="frameWidth">解いた画像（＝映像）の幅。この大きさの映像にだけ重ねる。</param>
    /// <param name="caption">左上に出す説明（解いた時刻・中心の座標など）。ASCII のみ。</param>
    public void SetResult(IReadOnlyList<Annotation> annotations, int frameWidth, int frameHeight, string caption)
    {
        double s = frameHeight / 1080.0;
        int thickness = Math.Max(1, (int)Math.Round(1.5 * s));
        double fontScale = Math.Max(0.35, 0.55 * s);
        int radius = Math.Max(6, (int)Math.Round(11 * s));
        const HersheyFonts font = HersheyFonts.HersheySimplex;
        var frameRect = new Rect(0, 0, frameWidth, frameHeight);

        // 透明（全 0）の層に描く。アンチエイリアスの縁は不透明度と色が同じ割合で薄くなる（premultiplied）
        using var layer = new Mat(frameHeight, frameWidth, MatType.CV_8UC4, Scalar.All(0));
        var rects = new List<Rect>();

        foreach (var a in annotations)
        {
            string label = AsciiName(a.Object);
            if (label.Length == 0) continue;
            var color = ColorOf(a.Object.Kind);
            var center = new Point((int)Math.Round(a.X), (int)Math.Round(a.Y));

            // 大きさの分かる天体は楕円、それ以外（恒星など）は星を隠さないよう少し大きめの円
            int labelDx;
            Rect markRect;
            if (a.MajorPx >= 10)
            {
                var axes = new Size(Math.Max(3, (int)Math.Round(a.MajorPx / 2)), Math.Max(3, (int)Math.Round(a.MinorPx / 2)));
                Cv2.Ellipse(layer, center, axes, a.AngleDeg, 0, 360, color, thickness, LineTypes.AntiAlias);
                labelDx = axes.Width;
                markRect = new Rect(center.X - axes.Width, center.Y - axes.Width, axes.Width * 2, axes.Width * 2);
            }
            else
            {
                Cv2.Circle(layer, center, radius, color, thickness, LineTypes.AntiAlias);
                labelDx = radius;
                markRect = new Rect(center.X - radius, center.Y - radius, radius * 2, radius * 2);
            }
            var org = new Point(center.X + labelDx + 4, center.Y - 4);
            Cv2.PutText(layer, label, org, font, fontScale, color, thickness, LineTypes.AntiAlias);
            var ts = Cv2.GetTextSize(label, font, fontScale, thickness, out int baseline);
            var textRect = new Rect(org.X, org.Y - ts.Height, ts.Width, ts.Height + baseline);
            rects.Add(Inflate(markRect | textRect, thickness + 2) & frameRect);
        }

        if (caption.Length > 0)
        {
            var org = new Point((int)(16 * s), (int)(34 * s));
            Cv2.PutText(layer, caption, org, font, fontScale, new Scalar(0, 0, 0, 255), thickness + 2, LineTypes.AntiAlias);
            Cv2.PutText(layer, caption, org, font, fontScale, new Scalar(255, 255, 255, 255), thickness, LineTypes.AntiAlias);
            var ts = Cv2.GetTextSize(caption, font, fontScale, thickness + 2, out int baseline);
            rects.Add(Inflate(new Rect(org.X, org.Y - ts.Height, ts.Width, ts.Height + baseline), thickness + 2) & frameRect);
        }

        var patches = new List<Patch>();
        foreach (var r in MergeOverlaps(rects))
        {
            if (r.Width <= 0 || r.Height <= 0) continue;
            using var roi = new Mat(layer, r);
            using var copy = roi.Clone();   // ROI は行が飛び飛びなので、詰めた形にしてから取り出す
            var pixels = new byte[r.Width * r.Height * 4];
            System.Runtime.InteropServices.Marshal.Copy(copy.Data, pixels, 0, pixels.Length);
            patches.Add(new Patch(r.X, r.Y, r.Width, r.Height, pixels));
        }
        _layer = new Layer(frameWidth, frameHeight, patches);
    }

    public void ApplyToFrame(byte[] bgraData, int frameWidth, int frameHeight)
    {
        var layer = _layer;
        if (!_enabled || layer == null || layer.Width != frameWidth || layer.Height != frameHeight) return;
        if (bgraData.Length < frameWidth * frameHeight * 4) return;

        foreach (var p in layer.Patches)
        {
            var src = p.Pixels;
            for (int row = 0; row < p.Height; row++)
            {
                int si = row * p.Width * 4;
                int di = ((p.Y + row) * frameWidth + p.X) * 4;
                for (int x = 0; x < p.Width; x++, si += 4, di += 4)
                {
                    int alpha = src[si + 3];
                    if (alpha == 0) continue;
                    if (alpha == 255)
                    {
                        bgraData[di] = src[si];
                        bgraData[di + 1] = src[si + 1];
                        bgraData[di + 2] = src[si + 2];
                        bgraData[di + 3] = 255;
                    }
                    else
                    {
                        // premultiplied: 出力 = 層の色 + 元の色 × (1 − 不透明度)
                        int inv = 255 - alpha;
                        bgraData[di] = (byte)Math.Min(255, src[si] + bgraData[di] * inv / 255);
                        bgraData[di + 1] = (byte)Math.Min(255, src[si + 1] + bgraData[di + 1] * inv / 255);
                        bgraData[di + 2] = (byte)Math.Min(255, src[si + 2] + bgraData[di + 2] * inv / 255);
                    }
                }
            }
        }
    }

    private static Rect Inflate(Rect r, int d) => new(r.X - d, r.Y - d, r.Width + d * 2, r.Height + d * 2);

    /// <summary>重なる矩形をまとめる（重なった所を 2 回合成すると、縁が濃くなるため）。</summary>
    private static List<Rect> MergeOverlaps(List<Rect> rects)
    {
        var list = rects.Where(r => r.Width > 0 && r.Height > 0).ToList();
        bool merged = true;
        while (merged)
        {
            merged = false;
            for (int i = 0; i < list.Count && !merged; i++)
                for (int j = i + 1; j < list.Count; j++)
                {
                    if (!list[i].IntersectsWith(list[j])) continue;
                    list[i] = list[i] | list[j];
                    list.RemoveAt(j);
                    merged = true;
                    break;
                }
        }
        return list;
    }

    // BGRA（A は不透明）
    private static Scalar ColorOf(SkyObjectKind kind) => kind switch
    {
        SkyObjectKind.Star => new Scalar(120, 225, 255, 255),      // 淡い黄
        SkyObjectKind.Messier => new Scalar(255, 200, 110, 255),   // 水色
        SkyObjectKind.NgcIc => new Scalar(140, 230, 140, 255),     // 淡い緑
        _ => new Scalar(200, 200, 200, 255),
    };

    /// <summary>Hershey フォントは ASCII しか描けないので、ASCII だけの名前を選ぶ（「Vega/α_Lyr」なら Vega）。</summary>
    private static string AsciiName(SkyObject obj)
        => obj.Names.FirstOrDefault(n => n.Length > 0 && n.All(c => c < 128)) ?? "";
}
