using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Media;

namespace Ink_Canvas.Plugins.Polygon
{
    /// <summary>立体图形棱/弧的分类：实线（可见）与虚线（被立体自身遮挡）。</summary>
    internal enum SolidEdgeKind
    {
        SolidLine,
        DashedLine,
        SolidEllipse,        // 完整椭圆
        SolidEllipseFrontArc,// 底椭圆前半（屏幕下半，可见）
        DashedEllipseBackArc,// 底椭圆后半（屏幕上半，被立体遮挡）
        SolidEllipseTop      // 顶椭圆（完整，可见）
    }

    /// <summary>
    /// 一条棱/一段弧。直线段用 P1/P2；椭圆用 Center/Rx/Ry（整椭圆）或
    /// Center/Rx/Ry + 前后半弧（底面椭圆的可见/遮挡两半）。Dashed 独立于 Kind 生效。
    /// </summary>
    internal sealed class SolidEdge
    {
        public SolidEdgeKind Kind;
        public bool Dashed;
        public Point P1, P2;
        public Point Center;
        public double Rx, Ry;
    }

    /// <summary>识别出的底面：圆/椭圆（用外接矩形）或按环绕顺序排列的多边形顶点。</summary>
    internal sealed class SolidBase
    {
        public bool IsCircle;
        public Point Center;
        public double Rx, Ry;          // 圆底：外接椭圆半径
        public Point[] Polygon;        // 多边形底：顶点（闭合，首尾不重复）
        public Rect Bounds;

        // ===== 多边形分类（识别后计算，供类型菜单使用）=====
        /// <summary>四边形且已拟合为正平行四边形。</summary>
        public bool IsParallelogram;
        /// <summary>四边形且相邻边接近垂直（画面上是矩形/正方形）。</summary>
        public bool IsRectangle;
        /// <summary>矩形且长短边接近。</summary>
        public bool IsSquare;
        /// <summary>顶点按角等分、边长接近 → 正多边形。</summary>
        public bool IsRegular;

        public int Sides { get { return Polygon == null ? 0 : Polygon.Length; } }
    }

    /// <summary>
    /// 立体图形几何：底面识别（一笔封闭墨迹 → 圆 / n 边形）与立体线稿投影。
    /// 投影采用教学线稿约定：顶面可见；底面/背面被自身遮挡的棱画虚线；
    /// 侧面可见性由「外法线 · probe」判定（probe 见各 Build 方法说明）。
    /// 全部为纯函数，便于离屏渲染验证。
    /// </summary>
    internal static class SolidGeometry
    {
        /// <summary>手绘“圆”压扁后的标准透视扁率（教科书柱体顶/底椭圆的 Ry/Rx）。</summary>
        public const double StandardBaseAspect = 0.42;

        /// <summary>扁率大于该值视为“想画圆但没压扁”，自动压成 <see cref="StandardBaseAspect"/>。</summary>
        private const double CircleSquashThreshold = 0.85;

        // ===== 底面识别 =====

        /// <summary>
        /// 由**逐点取点**得到的闭合顶点序列构造底面（与多边形绘制流程一致的那条路径）。
        /// 点数即边数、不再做 RDP 简化与边形猜测：用户点了几个点就是几边形。
        /// 取点画出来的是「正对观察者」的平面轮廓，这里把它解释成躺在地面上的底面
        /// （<see cref="ToGroundPlane"/>），再按四边形/正多边形做轻度规整。
        /// 少于 3 点时返回 null。
        /// </summary>
        /// <param name="picked">用户依次点击的顶点（不含闭合重复点）。</param>
        /// <param name="applyGroundPlane">是否转成地面透视；false 时按原样使用（用于预览对照）。</param>
        public static SolidBase FromPickedPoints(IList<Point> picked, bool applyGroundPlane = true)
        {
            if (picked == null) return null;

            // 去掉相邻重复点与首尾重合点
            var pts = new List<Point>();
            foreach (Point p in picked)
            {
                if (pts.Count > 0 && Distance(pts[pts.Count - 1], p) < 0.6) continue;
                pts.Add(p);
            }
            if (pts.Count > 1 && Distance(pts[0], pts[pts.Count - 1]) < 0.6) pts.RemoveAt(pts.Count - 1);

            if (pts.Count < 3 || pts.Count > 24) return null;

            var result = new SolidBase
            {
                IsCircle = false,
                Polygon = pts.ToArray(),
                Bounds = BoundsOf(pts.ToArray()),
                Center = Centroid(pts.ToArray())
            };
            ClassifyPolygon(result);

            if (applyGroundPlane)
            {
                result.Polygon = ToGroundPlane(result.Polygon, GroundSquash, GroundShear);
                RecomputeBounds(result);
            }
            return result;
        }

        /// <summary>按一组顶点重建 Bounds / Center（顶点被替换后调用）。</summary>
        public static void RecomputeBounds(SolidBase b)
        {
            if (b == null || b.Polygon == null || b.Polygon.Length < 3) return;
            b.Bounds = BoundsOf(b.Polygon);
            b.Center = Centroid(b.Polygon);
        }

        /// <summary>
        /// 把「画面上正对着画的平面多边形」解释成**水平放置在地面上**的多边形（斜二测透视）：
        /// 以形心为锚做纵向压缩 + 斜推，矩形由此变成平行四边形、正多边形变成斜置多边形。
        /// 这一步是棱柱/棱台/棱锥出立体感的关键——若直接把正对观察者的矩形拿去竖直拉伸，
        /// 得到的是「平面图形 + 几条竖线」，完全没有深度。
        /// 圆底不走这里（圆自身已按椭圆透视处理）。
        /// </summary>
        public static Point[] ToGroundPlane(Point[] poly, double squash, double shear)
        {
            if (poly == null || poly.Length < 3) return poly;
            Point c = Centroid(poly);
            var result = new Point[poly.Length];
            for (int i = 0; i < poly.Length; i++)
            {
                double dy = poly[i].Y - c.Y;
                result[i] = new Point(poly[i].X + shear * dy, c.Y + squash * dy);
            }
            return result;
        }

        /// <summary>地面透视的标准参数（斜二测观感）：纵向压缩 0.54、向右后退的斜推 0.42。</summary>
        public const double GroundSquash = 0.54;
        public const double GroundShear = 0.42;

        /// <summary>识别一笔墨迹是否为可用底面。非闭合 / 无法归类时返回 null。
        /// 先尝试多边形（RDP 顶点 + 贴合度校验，圆也会被贴合度拦下），再用收紧的圆判定兜底。</summary>
        public static SolidBase RecognizeBase(Stroke stroke)
        {
            if (stroke == null) return null;
            var pts = stroke.StylusPoints
                .Select(sp => sp.ToPoint())
                .ToList();
            int n = pts.Count;
            if (n < 8) return null;

            // 去重相邻近点
            var deduped = new List<Point>(n) { pts[0] };
            for (int i = 1; i < n; i++)
            {
                if (Distance(deduped[deduped.Count - 1], pts[i]) >= 0.6) deduped.Add(pts[i]);
            }
            if (deduped.Count < 8) return null;

            double perimeter = 0;
            for (int i = 1; i < deduped.Count; i++) perimeter += Distance(deduped[i - 1], deduped[i]);
            if (perimeter < 80) return null;

            // 闭合判定：首尾距离不超过周长的 1/4
            double gap = Distance(deduped[0], deduped[deduped.Count - 1]);
            if (gap > 0.25 * perimeter) return null;

            double minX = deduped.Min(p => p.X), maxX = deduped.Max(p => p.X);
            double minY = deduped.Min(p => p.Y), maxY = deduped.Max(p => p.Y);
            double w = maxX - minX, h = maxY - minY;
            if (w < 24 || h < 12) return null;

            var bounds = new Rect(minX, minY, w, h);
            var center = new Point((minX + maxX) / 2.0, (minY + maxY) / 2.0);

            // 多边形尝试：RDP 顶点（含索引）→ 合并过近 → 角点用相邻两边 PCA 直线交点细化
            //（RDP 的最大偏差点可能落在拐角旁的邻边采样上而"切角"，交点细化把角点拉回真实位置）
            // → 共线顶点折叠 → 偏差校验。圆的 RDP 顶点弧段偏差接近 eps 本身，会被偏差校验拦下。
            double eps = Math.Max(3.0, 0.012 * perimeter);
            var vertexIdx = SimplifyClosedIdx(deduped, eps);
            if (vertexIdx != null && vertexIdx.Count >= 3 && vertexIdx.Count <= 12)
            {
                double mergeGap = Math.Max(8.0, 0.06 * perimeter);
                var idx = new List<int> { vertexIdx[0] };
                for (int i = 1; i < vertexIdx.Count; i++)
                {
                    if (Distance(deduped[idx[idx.Count - 1]], deduped[vertexIdx[i]]) >= mergeGap)
                        idx.Add(vertexIdx[i]);
                }
                if (Distance(deduped[idx[0]], deduped[idx[idx.Count - 1]]) < mergeGap)
                    idx.RemoveAt(idx.Count - 1);

                if (idx.Count >= 3 && idx.Count <= 12)
                {
                    double acceptDev = Math.Max(4.0, 0.008 * perimeter);
                    var polygon = RefineCorners(deduped, idx);
                    CollapseCollinear(deduped, polygon, acceptDev);

                    if (polygon.Count >= 3 && polygon.Count <= 12 &&
                        MaxDeviationToPolygon(deduped, polygon) <= acceptDev)
                    {
                        var basePoly = new SolidBase
                        {
                            IsCircle = false,
                            Center = center,
                            Polygon = polygon.ToArray(),
                            Bounds = bounds
                        };
                        ClassifyPolygon(basePoly);
                        return basePoly;
                    }
                }
            }

            // 圆判定兜底：各点对拟合椭圆的归一化半径 ρ 的离散度要很小
            //（手绘圆噪声约 2~4%，多边形约 5%+，阈值取 0.045 区分）
            double rx = w / 2.0, ry = h / 2.0;
            double sum = 0, sum2 = 0;
            int samples = 0;
            foreach (Point p in deduped)
            {
                double nx = (p.X - center.X) / rx;
                double ny = (p.Y - center.Y) / ry;
                double rho = Math.Sqrt(nx * nx + ny * ny);
                sum += rho;
                sum2 += rho * rho;
                samples++;
            }
            double mean = sum / samples;
            double std = Math.Sqrt(Math.Max(0, sum2 / samples - mean * mean));
            if (Math.Abs(mean - 1.0) < 0.10 && std < 0.045)
            {
                // 手绘圆（扁率接近 1）按教科书透视压扁：柱体/锥体的底面在画面上本就是椭圆，
                // 不压扁会画成一个正对观察者的圆盘，侧棱从圆的左右极值竖直上升，观感很怪。
                if (ry / rx > CircleSquashThreshold) ry = rx * StandardBaseAspect;
                return new SolidBase
                {
                    IsCircle = true,
                    Center = center,
                    Rx = rx,
                    Ry = ry,
                    Bounds = new Rect(center.X - rx, center.Y - ry, rx * 2, ry * 2)
                };
            }

            return null;
        }

        // ===== 多边形分类与规整化 =====

        /// <summary>
        /// 多边形底面的规整化。
        /// 四边形**不做「吸附成轴对齐矩形」**：棱锥/棱台底面在教科书画法里本是平行四边形
        /// （透视下的正方形），吸成矩形会把透视抹平。改为拟合最近的正平行四边形
        /// （保留透视、只修正手绘抖动），再判断它是否已接近矩形/正方形，用于类型菜单命名。
        /// 其余边数若已接近正多边形，则吸附为正多边形。
        /// </summary>
        private static void ClassifyPolygon(SolidBase b)
        {
            if (b.Polygon == null || b.Polygon.Length < 3) return;

            if (b.Polygon.Length == 4 && TrySnapParallelogram(b.Polygon, out Point[] para))
            {
                b.Polygon = para;
                b.IsParallelogram = true;
                ClassifyQuadrilateral(para, out bool rectangle, out bool square);
                b.IsRectangle = rectangle;
                b.IsSquare = square;
                b.IsRegular = rectangle && square;
            }
            else
            {
                Point centroid = Centroid(b.Polygon);
                if (TrySnapRegular(b.Polygon, centroid, out Point[] regular))
                {
                    b.Polygon = regular;
                    b.IsRegular = true;
                }
            }

            b.Bounds = BoundsOf(b.Polygon);
            b.Center = Centroid(b.Polygon);
        }

        /// <summary>四边形是否已接近矩形 / 正方形（相邻两边夹角、边长比）。</summary>
        private static void ClassifyQuadrilateral(Point[] p, out bool rectangle, out bool square)
        {
            Vector ab = p[1] - p[0];
            Vector bc = p[2] - p[1];
            double la = ab.Length, lb = bc.Length;
            if (la < 1e-6 || lb < 1e-6)
            {
                rectangle = false;
                square = false;
                return;
            }
            double cos = Math.Abs((ab.X * bc.X + ab.Y * bc.Y) / (la * lb));
            rectangle = cos <= 0.09;                       // ≈ 夹角 85°~95°
            double ratio = Math.Min(la, lb) / Math.Max(la, lb);
            square = rectangle && ratio >= 0.90;           // 长短边相差 10% 以内
        }

        /// <summary>
        /// 拟合最近的正平行四边形：平行四边形满足 A+C = B+D = 2·形心，故对顶点关于形心对称。
        /// 顶点级误差超容差则不采用（形状本来就不规整，保持原样更贴合用户意图）。
        /// </summary>
        private static bool TrySnapParallelogram(Point[] poly, out Point[] result)
        {
            result = null;
            if (poly == null || poly.Length != 4) return false;

            Point c = Centroid(poly);
            var fitted = new[]
            {
                new Point(c.X + (poly[0].X - poly[2].X) / 2, c.Y + (poly[0].Y - poly[2].Y) / 2),
                new Point(c.X + (poly[1].X - poly[3].X) / 2, c.Y + (poly[1].Y - poly[3].Y) / 2),
                new Point(c.X - (poly[0].X - poly[2].X) / 2, c.Y - (poly[0].Y - poly[2].Y) / 2),
                new Point(c.X - (poly[1].X - poly[3].X) / 2, c.Y - (poly[1].Y - poly[3].Y) / 2)
            };

            double diag = Math.Max(Distance(fitted[0], fitted[2]), Distance(fitted[1], fitted[3]));
            if (diag < 1e-6) return false;
            double tolerance = 0.12 * diag;

            for (int i = 0; i < 4; i++)
            {
                if (Distance(poly[i], fitted[i]) > tolerance) return false;
            }

            double area = Math.Abs(SignedArea(fitted));
            if (area < 0.02 * diag * diag) return false;

            result = fitted;
            return true;
        }

        /// <summary>把多边形吸附成正多边形（顶点等角分布 + 等半径），误差超容差则不采用。</summary>
        private static bool TrySnapRegular(Point[] poly, Point centroid, out Point[] regular)
        {
            regular = null;
            int n = poly == null ? 0 : poly.Length;
            if (n < 3) return false;

            double sumSin = 0, sumCos = 0, radius = 0;
            var angles = new double[n];
            var radii = new double[n];
            for (int i = 0; i < n; i++)
            {
                Vector d = poly[i] - centroid;
                angles[i] = Math.Atan2(d.Y, d.X);
                radii[i] = d.Length;
                radius += radii[i];
            }
            radius /= n;
            if (radius < 1e-6) return false;

            for (int i = 0; i < n; i++)
            {
                double residual = angles[i] - i * 2 * Math.PI / n;
                sumSin += Math.Sin(residual);
                sumCos += Math.Cos(residual);
            }
            double offset = Math.Atan2(sumSin / n, sumCos / n);

            double worst = 0;
            for (int i = 0; i < n; i++)
            {
                double a = offset + i * 2 * Math.PI / n;
                var target = new Point(centroid.X + radius * Math.Cos(a), centroid.Y + radius * Math.Sin(a));
                worst = Math.Max(worst, Distance(poly[i], target));
            }
            // 顶点偏离正多边形半径 12% 以内才吸附；手绘抖动一般 3~8%
            if (worst / radius > 0.12) return false;

            var result = new Point[n];
            for (int i = 0; i < n; i++)
            {
                double a = offset + i * 2 * Math.PI / n;
                result[i] = new Point(centroid.X + radius * Math.Cos(a), centroid.Y + radius * Math.Sin(a));
            }
            regular = result;
            return true;
        }

        private static Point Centroid(Point[] poly)
        {
            double cx = 0, cy = 0;
            foreach (Point p in poly) { cx += p.X; cy += p.Y; }
            return new Point(cx / poly.Length, cy / poly.Length);
        }

        private static Rect BoundsOf(Point[] poly)
        {
            double minX = poly.Min(p => p.X), maxX = poly.Max(p => p.X);
            double minY = poly.Min(p => p.Y), maxY = poly.Max(p => p.Y);
            return new Rect(minX, minY, maxX - minX, maxY - minY);
        }

        private static double SignedArea(IList<Point> poly)
        {
            double area = 0;
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                Point a = poly[i];
                Point b = poly[(i + 1) % n];
                area += a.X * b.Y - b.X * a.Y;
            }
            return area / 2.0;
        }

        /// <summary>所有采样点到顶点多边形边界的最大距离。</summary>
        private static double MaxDeviationToPolygon(List<Point> pts, List<Point> polygon)
        {
            double maxDev = 0;
            int n = polygon.Count;
            foreach (Point p in pts)
            {
                double best = double.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    int j = (i + 1) % n;
                    best = Math.Min(best, PointLineDistance(p, polygon[i], polygon[j]));
                }
                maxDev = Math.Max(maxDev, best);
            }
            return maxDev;
        }

        /// <summary>闭合曲线的 RDP 简化：返回保留点在原序列中的索引（升序、含首尾）。</summary>
        private static List<int> SimplifyClosedIdx(List<Point> pts, double eps)
        {
            int n = pts.Count;
            if (n < 3) return null;

            // 锚：距起点最远的点，把闭环拆成两段开放折线
            int anchor = 0;
            double best = -1;
            for (int i = 1; i < n; i++)
            {
                double d = Distance(pts[0], pts[i]);
                if (d > best) { best = d; anchor = i; }
            }

            var first = new List<int>();
            var second = new List<int>();
            for (int i = 0; i <= anchor; i++) first.Add(i);
            for (int i = anchor; i < n; i++) second.Add(i);
            second.Add(0);

            var a = SimplifyOpenIdx(pts, first, eps);
            var b = SimplifyOpenIdx(pts, second, eps);
            if (a == null || b == null) return null;

            // a: p0..anchor，b: anchor..p0 —— 拼接去掉重复的 anchor 与 p0
            var result = new List<int>(a);
            for (int i = 1; i < b.Count - 1; i++) result.Add(b[i]);
            return result;
        }

        private static List<int> SimplifyOpenIdx(List<Point> pts, List<int> idx, double eps)
        {
            if (idx.Count < 2) return null;
            var keep = new bool[idx.Count];
            keep[0] = true;
            keep[idx.Count - 1] = true;
            var stack = new Stack<KeyValuePair<int, int>>();
            stack.Push(new KeyValuePair<int, int>(0, idx.Count - 1));
            while (stack.Count > 0)
            {
                var range = stack.Pop();
                int lo = range.Key, hi = range.Value;
                if (hi - lo < 2) continue;
                double maxD = 0;
                int maxI = -1;
                for (int i = lo + 1; i < hi; i++)
                {
                    double d = PointLineDistance(pts[idx[i]], pts[idx[lo]], pts[idx[hi]]);
                    if (d > maxD) { maxD = d; maxI = i; }
                }
                if (maxI >= 0 && maxD > eps)
                {
                    keep[maxI] = true;
                    stack.Push(new KeyValuePair<int, int>(lo, maxI));
                    stack.Push(new KeyValuePair<int, int>(maxI, hi));
                }
            }
            var result = new List<int>();
            for (int i = 0; i < idx.Count; i++)
                if (keep[i]) result.Add(idx[i]);
            return result;
        }

        /// <summary>
        /// 角点细化：顶点 k 重定位为「相邻两边采样 PCA 直线的交点」。
        /// 圆角化/噪声造成的角点内缩与偏移由此回归真实角点。
        /// </summary>
        private static List<Point> RefineCorners(List<Point> samples, List<int> idx)
        {
            int n = idx.Count;
            var result = new List<Point>(n);
            for (int k = 0; k < n; k++)
            {
                int prev = idx[(k - 1 + n) % n];
                int cur = idx[k];
                int next = idx[(k + 1) % n];
                Point corner = samples[cur];

                bool okA = TryFitSegmentLine(samples, prev, cur, out Point pA, out Vector dA);
                bool okB = TryFitSegmentLine(samples, cur, next, out Point pB, out Vector dB);
                if (okA && okB)
                {
                    double cross = dA.X * dB.Y - dA.Y * dB.X;
                    if (Math.Abs(cross) > 0.25)
                    {
                        Vector diff = pB - pA;
                        double t = (diff.X * dB.Y - diff.Y * dB.X) / cross;
                        Point x = pA + t * dA;
                        double span = Distance(samples[prev], samples[next]);
                        if (!double.IsNaN(x.X) && Distance(x, corner) <= 0.6 * Math.Max(1.0, span) && IsFinite(x))
                            corner = x;
                    }
                }
                result.Add(corner);
            }
            return result;
        }

        /// <summary>取 from..to 之间（环形顺序、含端点、去两端 20%）的采样并做 PCA 直线拟合。</summary>
        private static bool TryFitSegmentLine(List<Point> samples, int from, int to, out Point centroid, out Vector dir)
        {
            centroid = default;
            dir = default;
            var seg = new List<Point>();
            int n = samples.Count;
            int i = from;
            int guard = 0;
            while (guard++ <= n)
            {
                seg.Add(samples[i]);
                if (i == to) break;
                i = (i + 1) % n;
            }
            if (seg.Count < 4) return false;

            int cut = Math.Max(1, (int)(seg.Count * 0.2));
            if (seg.Count - 2 * cut < 2) cut = 0;
            if (cut > 0)
            {
                seg.RemoveRange(0, cut);
                seg.RemoveRange(seg.Count - cut, cut);
            }
            if (seg.Count < 3) return false;

            double sx = 0, sy = 0;
            foreach (Point p in seg) { sx += p.X; sy += p.Y; }
            centroid = new Point(sx / seg.Count, sy / seg.Count);
            double sxx = 0, sxy = 0, syy = 0;
            foreach (Point p in seg)
            {
                double dx = p.X - centroid.X, dy = p.Y - centroid.Y;
                sxx += dx * dx;
                sxy += dx * dy;
                syy += dy * dy;
            }
            double ang = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
            dir = new Vector(Math.Cos(ang), Math.Sin(ang));
            return true;
        }

        /// <summary>
        /// 共线顶点折叠：移除某顶点后其余采样到多边形的最大偏差仍达标时移除该顶点
        ///（RDP 可能在长直边中段留下几何上共线的顶点，影响边数命名）。
        /// </summary>
        private static void CollapseCollinear(List<Point> samples, List<Point> polygon, double acceptDev)
        {
            bool changed = true;
            while (changed && polygon.Count > 3)
            {
                changed = false;
                for (int k = polygon.Count - 1; k >= 0 && polygon.Count > 3; k--)
                {
                    var without = polygon.Where((p, i) => i != k).ToList();
                    if (MaxDeviationToPolygon(samples, without) <= acceptDev)
                    {
                        polygon.RemoveAt(k);
                        changed = true;
                    }
                }
            }
        }

        private static bool IsFinite(Point p)
        {
            return !(double.IsNaN(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.X) || double.IsInfinity(p.Y));
        }

        private static double PointLineDistance(Point p, Point a, Point b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) return Distance(p, a);
            return Math.Abs((p.X - a.X) * dy - (p.Y - a.Y) * dx) / len;
        }

        // ===== 曲面立体投影 =====

        /// <summary>圆柱：底椭圆前半实线/后半虚线，顶椭圆全实线，两条竖直母线（在椭圆左右极值处）。</summary>
        public static List<SolidEdge> BuildCylinder(SolidBase b, double height)
        {
            var edges = new List<SolidEdge>();
            double topCy = b.Center.Y - height;
            AddBottomEllipse(edges, b);
            edges.Add(new SolidEdge
            {
                Kind = SolidEdgeKind.SolidEllipseTop,
                Center = new Point(b.Center.X, topCy),
                Rx = b.Rx,
                Ry = b.Ry
            });
            AddSolidLine(edges, new Point(b.Center.X - b.Rx, b.Center.Y), new Point(b.Center.X - b.Rx, topCy));
            AddSolidLine(edges, new Point(b.Center.X + b.Rx, b.Center.Y), new Point(b.Center.X + b.Rx, topCy));
            return edges;
        }

        /// <summary>圆锥：底椭圆前实后虚，顶点在底面中心正上方，两条母线与底椭圆相切。</summary>
        public static List<SolidEdge> BuildCone(SolidBase b, double height)
        {
            var edges = new List<SolidEdge>();
            AddBottomEllipse(edges, b);
            var apex = new Point(b.Center.X, b.Center.Y - height);

            foreach (Point tangent in TangentPointsFromPoint(b, apex))
            {
                AddSolidLine(edges, apex, tangent);
            }
            return edges;
        }

        /// <summary>圆台：底椭圆前实后虚，顶椭圆（等比缩小 topScale），两条外公切线与两椭圆同时相切。</summary>
        public static List<SolidEdge> BuildFrustum(SolidBase b, double height, double topScale)
        {
            var edges = new List<SolidEdge>();
            double topCy = b.Center.Y - height;
            var topCenter = new Point(b.Center.X, topCy);
            AddBottomEllipse(edges, b);
            edges.Add(new SolidEdge
            {
                Kind = SolidEdgeKind.SolidEllipseTop,
                Center = topCenter,
                Rx = b.Rx * topScale,
                Ry = b.Ry * topScale
            });

            foreach (var line in ExternalTangents(b.Center, b.Rx, b.Ry, topCenter, topScale))
            {
                AddSolidLine(edges, line.Item1, line.Item2);
            }
            return edges;
        }

        /// <summary>球：外轮廓为圆，内部虚线赤道椭圆。</summary>
        public static List<SolidEdge> BuildSphere(SolidBase b)
        {
            double r = Math.Max(12.0, b.Rx);
            var center = b.Center;
            return new List<SolidEdge>
            {
                new SolidEdge { Kind = SolidEdgeKind.SolidEllipse, Center = center, Rx = r, Ry = r },
                new SolidEdge { Kind = SolidEdgeKind.SolidEllipse, Center = center, Rx = r * 0.98, Ry = r * 0.34, Dashed = true }
            };
        }

        // ===== 多面体投影 =====

        /// <summary>
        /// 棱柱：多边形是**底面**（平放在画面上），顶面由底面竖直上移 height 得到。
        /// 与圆柱一致——底面在下、顶面在上，底面被自身遮住的后缘画虚线、顶面全实线。
        /// 边数完全由底面点数决定，不假定任何固定边形。
        /// </summary>
        public static List<SolidEdge> BuildPrism(Point[] basePolygon, double height)
        {
            int n = basePolygon.Length;
            var edges = new List<SolidEdge>();
            if (n < 3) return edges;

            var top = new Point[n];
            for (int i = 0; i < n; i++) top[i] = new Point(basePolygon[i].X, basePolygon[i].Y - height);

            bool[] faceVisible = VisibleFaces(basePolygon, new Vector(0, 1));
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                AddLine(edges, basePolygon[i], basePolygon[j], faceVisible[i]);  // 底边：随侧面
                AddLine(edges, top[i], top[j], true);                            // 顶边：顶面可见
                bool connectorVisible = faceVisible[(i - 1 + n) % n] || faceVisible[i];
                AddLine(edges, basePolygon[i], top[i], connectorVisible);        // 竖棱
            }
            return edges;
        }

        /// <summary>
        /// 棱台：多边形是**下底面**，顶面同样朝向观察者（能被看见）。
        /// 下底面被自身遮住 → 底边随其侧面可见性；顶面全实线；侧棱随相邻两侧面。
        /// </summary>
        public static List<SolidEdge> BuildPrismFrustum(Point[] basePolygon, double height, double topScale)
        {
            int n = basePolygon.Length;
            var edges = new List<SolidEdge>();
            if (n < 3) return edges;

            Point centroid = Centroid(basePolygon);
            var top = new Point[n];
            for (int i = 0; i < n; i++)
            {
                top[i] = new Point(
                    centroid.X + (basePolygon[i].X - centroid.X) * topScale,
                    centroid.Y + (basePolygon[i].Y - centroid.Y) * topScale - height);
            }

            bool[] faceVisible = VisibleFaces(basePolygon, new Vector(0, 1));
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                AddLine(edges, basePolygon[i], basePolygon[j], faceVisible[i]);
                AddLine(edges, top[i], top[j], true);
                bool lateralVisible = faceVisible[(i - 1 + n) % n] || faceVisible[i];
                AddLine(edges, basePolygon[i], top[i], lateralVisible);
            }
            return edges;
        }

        /// <summary>
        /// 棱锥：多边形是**底面**（已由 <see cref="ToGroundPlane"/> 转成地面透视形），顶点由调用方给出。
        /// 底面被自身遮住 → 底边随其侧面可见性（背面那条虚线）；侧棱随相邻两侧面。
        /// </summary>
        public static List<SolidEdge> BuildPyramid(Point[] basePolygon, Point apex)
        {
            int n = basePolygon.Length;
            var edges = new List<SolidEdge>();
            if (n < 3) return edges;

            bool[] faceVisible = VisibleFaces(basePolygon, new Vector(0, 1));
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                AddLine(edges, basePolygon[i], basePolygon[j], faceVisible[i]);
                bool lateralVisible = faceVisible[i] || faceVisible[(i - 1 + n) % n];
                AddLine(edges, apex, basePolygon[i], lateralVisible);
            }
            return edges;
        }

        /// <summary>
        /// 棱锥顶点：底面形心沿「屏幕上方向」抬高 height。
        /// 注意底面已被压成地面透视（其形心是屏幕位置），顶点必须沿屏幕竖直方向升高，
        /// 不能直接把形心平移——否则顶点会落进底面内部，棱锥退化成一张网。
        /// </summary>
        public static Point PyramidApex(Point[] basePolygon, double height)
        {
            Point c = Centroid(basePolygon);
            return new Point(c.X, c.Y - Math.Max(12.0, height));
        }

        // ===== 可见性 =====
        //
        // 判据：侧面「外法线与 probe 的点积 > −0.15」即视为可见。
        // probe 取「画面上远离观察者的方向」，两种立体取值不同：
        // · 棱柱：probe = depth（手绘多边形是正面，立体沿 depth 后退）；
        // · 棱锥/棱台：probe = 屏幕下方 (0,1)（底面在下、顶点在上，观察者在下方前方）。
        // 阈值取负值是为了让正好侧向的轮廓面也算可见——手绘线稿的轮廓绝不能是虚线。
        // 底面外法线由「背离形心」确定，因此与手绘环绕方向（顺/逆时针）无关。

        private const double FaceDotVisible = -0.15;

        private static bool[] VisibleFaces(Point[] polygon, Vector probe)
        {
            int n = polygon.Length;
            var result = new bool[n];
            Vector p = probe;
            if (p.Length < 1e-6) p = new Vector(0, 1);
            p.Normalize();

            for (int i = 0; i < n; i++)
            {
                Vector outward = OutwardNormal(polygon, i);
                result[i] = (outward.X * p.X + outward.Y * p.Y) > FaceDotVisible;
            }
            return result;
        }

        /// <summary>底边 i 的外法线（背离形心，因此与环绕方向无关）。</summary>
        private static Vector OutwardNormal(Point[] polygon, int i)
        {
            int n = polygon.Length;
            int j = (i + 1) % n;
            double cx = 0, cy = 0;
            foreach (Point p in polygon) { cx += p.X; cy += p.Y; }
            var mid = new Point((polygon[i].X + polygon[j].X) / 2.0, (polygon[i].Y + polygon[j].Y) / 2.0);
            double dx = polygon[j].X - polygon[i].X, dy = polygon[j].Y - polygon[i].Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) return new Vector(0, -1);

            var n1 = new Vector(dy / len, -dx / len);
            var toCenter = new Vector(cx / n - mid.X, cy / n - mid.Y);
            if (n1.X * toCenter.X + n1.Y * toCenter.Y > 0) n1 = new Vector(-n1.X, -n1.Y);
            return n1;
        }

        // ===== 椭圆切线（解析解，归一化到单位圆） =====

        /// <summary>
        /// 外部一点向椭圆作的两条切线，返回切点（屏幕坐标）。
        /// 归一化 x'=(x-cx)/rx、y'=(y-cy)/ry 把椭圆变成单位圆，
        /// 切点角 = 指向该点方向 ± acos(1/距离)。
        /// </summary>
        public static List<Point> TangentPointsFromPoint(SolidBase b, Point p)
        {
            var result = new List<Point>();
            double dx = (p.X - b.Center.X) / b.Rx;
            double dy = (p.Y - b.Center.Y) / b.Ry;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist <= 1.0001) return result;

            double baseAngle = Math.Atan2(dy, dx);
            double theta = Math.Acos(Math.Min(1.0, 1.0 / dist));
            foreach (double sign in new[] { 1.0, -1.0 })
            {
                double a = baseAngle + sign * theta;
                result.Add(new Point(b.Center.X + b.Rx * Math.Cos(a),
                                     b.Center.Y + b.Ry * Math.Sin(a)));
            }
            return result;
        }

        /// <summary>
        /// 两椭圆的外公切线（各与两椭圆相切，切点法向相同）。归一化成「单位圆 + 半径 topScale 的圆」：
        /// 切点法向 n 满足 n·(c2−c1) = r1 − r2，故法向角 = 连心线方向 ± acos((r1−r2)/d)。
        /// 返回两条线段：(底椭圆切点, 顶椭圆切点)。
        /// </summary>
        public static List<Tuple<Point, Point>> ExternalTangents(
            Point bottomCenter, double rx, double ry, Point topCenter, double topScale)
        {
            var result = new List<Tuple<Point, Point>>();
            if (rx < 1e-6 || ry < 1e-6) return result;

            double dx = (topCenter.X - bottomCenter.X) / rx;
            double dy = (topCenter.Y - bottomCenter.Y) / ry;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            const double r1 = 1.0;
            double r2 = topScale;
            if (dist < 1e-6 || dist < Math.Abs(r1 - r2)) return result;

            double baseAngle = Math.Atan2(dy, dx);
            double cosDelta = (r1 - r2) / dist;
            cosDelta = Math.Max(-1.0, Math.Min(1.0, cosDelta));
            double delta = Math.Acos(cosDelta);

            foreach (double sign in new[] { 1.0, -1.0 })
            {
                double phi = baseAngle + sign * delta;
                double nx = Math.Cos(phi), ny = Math.Sin(phi);
                var p1 = new Point(bottomCenter.X + nx * rx, bottomCenter.Y + ny * ry);
                var p2 = new Point(bottomCenter.X + (dx + r2 * nx) * rx,
                                   bottomCenter.Y + (dy + r2 * ny) * ry);
                result.Add(Tuple.Create(p1, p2));
            }
            return result;
        }

        // ===== 小工具 =====

        private static void AddBottomEllipse(List<SolidEdge> edges, SolidBase b)
        {
            edges.Add(new SolidEdge { Kind = SolidEdgeKind.SolidEllipseFrontArc, Center = b.Center, Rx = b.Rx, Ry = b.Ry });
            edges.Add(new SolidEdge { Kind = SolidEdgeKind.DashedEllipseBackArc, Center = b.Center, Rx = b.Rx, Ry = b.Ry });
        }

        private static void AddSolidLine(List<SolidEdge> edges, Point p1, Point p2)
        {
            edges.Add(new SolidEdge { Kind = SolidEdgeKind.SolidLine, P1 = p1, P2 = p2 });
        }

        private static void AddLine(List<SolidEdge> edges, Point p1, Point p2, bool solid)
        {
            edges.Add(new SolidEdge { Kind = solid ? SolidEdgeKind.SolidLine : SolidEdgeKind.DashedLine, P1 = p1, P2 = p2 });
        }

        private static double Distance(Point a, Point b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }
    }
}
