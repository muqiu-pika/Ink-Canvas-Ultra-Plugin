using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;

namespace Ink_Canvas.Plugins.Polygon
{
    /// <summary>
    /// 把直线 / 圆弧几何转换成真正的 <see cref="Stroke"/> 墨迹。
    ///
    /// 为什么必须是 Stroke：宿主（ICU）的橡皮擦（EraseByPoint / EraseByStroke）与
    /// 套索选择（Select）都只作用于 <c>InkCanvas.Strokes</c> 集合。
    /// 插件此前把图形画成普通 Canvas 里的 Path 元素（且 IsHitTestVisible=false），
    /// 既不被命中测试，也不在 Strokes 里，因此橡皮与套索完全无法操作。
    /// 改为写入 Strokes 后，绘制结果与内置图形一样可擦、可选、可撤销。
    /// </summary>
    internal static class GeometryStrokeBuilder
    {
        /// <summary>圆弧采样段数：足够平滑，又不会让 Stroke 点数爆炸。</summary>
        private const int ArcSegments = 48;

        /// <summary>直线段 → Stroke（两点，最短路径）。dash 由调用方切成多段实现。</summary>
        public static Stroke Line(Point a, Point b, Color color, double thickness)
        {
            var points = new StylusPointCollection();
            points.Add(new StylusPoint(a.X, a.Y));
            // 零长度段会产生退化墨迹，插入一个极小偏移保证可见可擦
            if (Math.Abs(a.X - b.X) < 0.01 && Math.Abs(a.Y - b.Y) < 0.01)
                points.Add(new StylusPoint(b.X + 0.5, b.Y + 0.5));
            else
                points.Add(new StylusPoint(b.X, b.Y));
            return MakeStroke(points, color, thickness);
        }

        /// <summary>
        /// 圆弧段 → Stroke：按圆心/半径/扫掠方向采样成折线点。
        /// 三点共线或退化时自动退回直线。
        /// </summary>
        public static Stroke Arc(Point a, Point mid, Point b, Color color, double thickness)
        {
            var pts = ArcPoints(a, mid, b);
            if (pts == null || pts.Count < 2) return Line(a, b, color, thickness);
            var collection = new StylusPointCollection(pts.Count);
            foreach (Point p in pts) collection.Add(new StylusPoint(p.X, p.Y));
            return MakeStroke(collection, color, thickness);
        }

        /// <summary>圆弧采样点（三点共线/退化时返回 null，交由调用方退回直线）。</summary>
        public static List<Point> ArcPoints(Point a, Point mid, Point b)
        {
            Point center;
            double radius;
            bool clockwise;
            double sweep;
            if (!TryComputeArc(a, mid, b, out center, out radius, out clockwise, out sweep))
                return null;

            double angleStart = Math.Atan2(a.Y - center.Y, a.X - center.X);
            // 扫掠方向必须与预览用的 WPF ArcSegment 保持一致，否则转成墨迹后弧会翻到另一侧
            // （表现为"底面部分线段位置变掉"）。
            //
            // TryComputeArc 的 clockwise 判定基于 Math.Atan2 的数学角（Y 轴向上），
            // 而 ArcSegment 的 SweepDirection 基于屏幕坐标（Y 轴向下），两者定义相反：
            //   clockwise=true  → ArcSegment 用 Clockwise     → 数学角应递减（-sweep）
            // 经实测校验（ArcSideTest）：clockwise 为 true 时若取 -sweep，采样点会向下鼓，
            // 与 ArcSegment 向上鼓相反；因此这里取 +sweep。
            double delta = clockwise ? sweep : -sweep;

            var pts = new List<Point>(ArcSegments + 1);
            for (int i = 0; i <= ArcSegments; i++)
            {
                double t = (double)i / ArcSegments;
                double angle = angleStart + delta * t;
                pts.Add(new Point(
                    center.X + radius * Math.Cos(angle),
                    center.Y + radius * Math.Sin(angle)));
            }
            // 端点对齐到精确输入点，避免采样误差导致首尾接缝
            pts[0] = a;
            pts[pts.Count - 1] = b;
            return pts;
        }

        private static Stroke MakeStroke(StylusPointCollection points, Color color, double thickness)
        {
            var da = new DrawingAttributes
            {
                Color = color,
                Width = thickness,
                Height = thickness,
                FitToCurve = false,          // 直线/圆弧必须保持几何形状，不能被曲线拟合扭曲
                IgnorePressure = true,       // 统一线宽，与插件原本的视觉一致
                StylusTip = StylusTip.Ellipse
            };
            return new Stroke(points, da);
        }

        /// <summary>
        /// 虚线表达：WPF 墨迹（Stroke）不支持 DashStyle，因此把一段几何切成"实线段 + 空隙"交替的
        /// 多段短墨迹，视觉上等价于虚线，且每一小段都是可擦、可选、可撤销的真正墨迹。
        /// dashes/gap 为线宽的倍数，与插件原本 Path 的 StrokeDashArray(5,3) 对应。
        /// </summary>
        public const double DashLengthFactor = 5.0;
        public const double DashGapFactor = 3.0;

        /// <summary>把已采样点按"实 5 / 空 3（线宽倍数）"切段，返回多段实线段。</summary>
        public static List<Stroke> DashedFromPoints(IList<Point> pts, Color color, double thickness)
        {
            var result = new List<Stroke>();
            if (pts == null || pts.Count < 2) return result;

            double dashLen = Math.Max(2.0, thickness * DashLengthFactor);
            double gapLen = Math.Max(1.5, thickness * DashGapFactor);
            double period = dashLen + gapLen;

            // 计算累积弧长
            var lengths = new double[pts.Count];
            for (int i = 1; i < pts.Count; i++)
            {
                double dx = pts[i].X - pts[i - 1].X, dy = pts[i].Y - pts[i - 1].Y;
                lengths[i] = lengths[i - 1] + Math.Sqrt(dx * dx + dy * dy);
            }
            double total = lengths[pts.Count - 1];
            if (total <= 0.01) return result;

            for (double start = 0; start < total; start += period)
            {
                double end = Math.Min(start + dashLen, total);
                var seg = SamplePointsInRange(pts, lengths, start, end);
                if (seg.Count >= 2)
                {
                    var coll = new StylusPointCollection(seg.Count);
                    foreach (Point p in seg) coll.Add(new StylusPoint(p.X, p.Y));
                    result.Add(MakeStroke(coll, color, thickness));
                }
            }
            return result;
        }

        /// <summary>取折线上 [s,e] 弧长区间的点（含精确端点）。</summary>
        private static List<Point> SamplePointsInRange(IList<Point> pts, double[] lengths, double s, double e)
        {
            var result = new List<Point>();
            for (int i = 0; i < pts.Count; i++)
            {
                if (lengths[i] > s && lengths[i] < e) result.Add(pts[i]);
            }
            Point ps = PointAtLength(pts, lengths, s);
            Point pe = PointAtLength(pts, lengths, e);
            var final = new List<Point>(result.Count + 2) { ps };
            final.AddRange(result);
            final.Add(pe);
            return final;
        }

        private static Point PointAtLength(IList<Point> pts, double[] lengths, double len)
        {
            if (len <= 0) return pts[0];
            if (len >= lengths[pts.Count - 1]) return pts[pts.Count - 1];
            for (int i = 1; i < pts.Count; i++)
            {
                if (lengths[i] >= len)
                {
                    double seg = lengths[i] - lengths[i - 1];
                    double t = seg <= 0.0001 ? 0 : (len - lengths[i - 1]) / seg;
                    return new Point(
                        pts[i - 1].X + (pts[i].X - pts[i - 1].X) * t,
                        pts[i - 1].Y + (pts[i].Y - pts[i - 1].Y) * t);
                }
            }
            return pts[pts.Count - 1];
        }

        /// <summary>
        /// 由弧上三点求圆心、半径、方向与实际跨度。
        /// 与两个控制器中已有的 TryComputeArc 保持同一套数学（共用逻辑，避免漂移）。
        /// </summary>
        public static bool TryComputeArc(Point a, Point mid, Point b,
            out Point center, out double radius, out bool clockwise, out double sweep)
        {
            center = new Point();
            radius = 0;
            clockwise = true;
            sweep = 0;

            double x = a.X, y = a.Y;
            double x2 = mid.X, y2 = mid.Y;
            double x3 = b.X, y3 = b.Y;

            double denom = 2.0 * (x * (y3 - y2) + x3 * (y2 - y) + x2 * (y - y3));
            if (Math.Abs(denom) < 0.0001) return false;

            double sq1 = x * x + y * y;
            double sq2 = x3 * x3 + y3 * y3;
            double sq3 = x2 * x2 + y2 * y2;
            double cx = (sq1 * (y3 - y2) + sq2 * (y2 - y) + sq3 * (y - y3)) / denom;
            double cy = (sq1 * (x2 - x3) + sq2 * (x - x2) + sq3 * (x3 - x)) / denom;
            double r = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
            if (double.IsNaN(r) || double.IsInfinity(r) || r > 100000.0) return false;

            double angleStart = Math.Atan2(y - cy, x - cx);
            double angleEnd = Math.Atan2(y3 - cy, x3 - cx);
            double angleMid = Math.Atan2(y2 - cy, x2 - cx);

            Func<double, double> normalize = delegate (double angle)
            {
                while (angle < 0) angle += Math.PI * 2.0;
                while (angle >= Math.PI * 2.0) angle -= Math.PI * 2.0;
                return angle;
            };

            double sweepToEnd = normalize(angleEnd - angleStart);
            bool cw = normalize(angleMid - angleStart) <= sweepToEnd + 1e-6;
            double s = cw ? sweepToEnd : normalize(angleStart - angleEnd);

            center = new Point(cx, cy);
            radius = r;
            clockwise = cw;
            sweep = s;
            return true;
        }
    }
}
