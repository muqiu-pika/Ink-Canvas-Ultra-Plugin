using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
// 宿主存在同名类型 Ink_Canvas.Canvas（命名空间成员优先于 using 别名，别名须换名）
using WpfCanvas = System.Windows.Controls.Canvas;

namespace Ink_Canvas.Plugins.Polygon
{
    /// <summary>立体图形类型。</summary>
    internal enum SolidType
    {
        Cylinder,   // 圆柱
        Cone,       // 圆锥
        Frustum,    // 圆台
        Sphere,     // 球
        Prism,      // 棱柱
        FrustumPrism,// 棱台
        Pyramid     // 棱锥
    }

    /// <summary>会话阶段：画底面 → 选类型 → 拖拽定参。</summary>
    internal enum SolidPhase
    {
        DrawBase,
        PickType,
        AdjustAndCommit
    }

    /// <summary>
    /// 立体图形绘制控制器：底面优先的立体线稿会话（参考 GeoGebra「底面 → 拉伸」模型）。
    /// ① 保持画笔模式，用户直接画一笔封闭底面（圆/椭圆或任意多边形）；
    /// ② 识别成功即把该笔替换为规整化后的轮廓（圆压成教科书透视椭圆、矩形/正多边形吸附、
    ///    顶点吸附到识别出的几何），使线稿与画布上的轮廓严格重合，可撤销；
    /// ③ 在底面旁弹出类型选择框（圆底：圆柱/圆锥/圆台/球；多边形底：棱柱/棱台/棱锥），
    ///    期间暂停画笔（EditingMode=None），可点「重画」回到 ①；
    /// ④ 选定类型后拖拽定参：移动指针实时预览线稿，按下→拖动→松开即提交；
    /// ⑤ 提交为正式线稿：可见棱实线、被立体自身遮挡的棱虚线，颜色/线宽跟随「墨迹选项」，
    ///    走 CommitElementInsertHistory 记入撤销历史；Esc 取消。
    /// </summary>
    internal sealed class SolidDrawingController
    {
        private enum InputSource { None, Mouse, Stylus, Touch }

        private const double SuppressMilliseconds = 350.0;
        private const double MoveThrottleMilliseconds = 8.0;
        private const double MinHeight = 24.0;
        private const double DefaultHeightFactor = 0.9;   // 默认高度 = 底面宽 × 0.9
        private const double FrustumTopScale = 0.6;       // 圆台顶面缩放
        private const double PrismFrustumTopScale = 0.55; // 棱台顶面缩放
        private const double DefaultDepthFactor = 0.55;   // 棱柱默认位移长度 = 底面宽 × 0.55
        private const double DefaultDepthAngleDeg = -38;  // 默认位移方向（右上，屏幕角度）

        private readonly IPluginHost _host;
        private InkCanvas _canvas;
        private InkCanvasEditingMode _previousEditingMode;
        private bool _finished;
        private double _dpiScale = 1.0;

        private SolidPhase _phase = SolidPhase.DrawBase;
        private SolidBase _base;
        private SolidType _type;
        private Stroke _baseStrokeCandidate;
        /// <summary>底面笔迹是否已替换为规整轮廓（撤销栈里已记一次形状识别）。</summary>
        private bool _baseNormalized;

        // 自定义参数
        private Vector _depth;              // 棱柱位移
        private Point _apex;                // 棱锥顶点
        private double _height;             // 圆柱/圆锥/圆台/棱台高度
        private Point _lastCursor;
        private bool _hasCursor;

        // 输入去重
        private InputSource _source = InputSource.None;
        private TouchDevice _activeTouchDevice;
        private DateTime _suppressUntil = DateTime.MinValue;
        private bool _pressedInsidePopup;
        private DateTime _lastMoveUtc = DateTime.MinValue;
        private Point _pressPoint;

        // 视觉层
        private WpfCanvas _tempLayer;       // 提示/弹窗
        private WpfCanvas _geometryLayer;   // 立体线稿（预览与正式共用，提交时整体入历史）
        private Border _typePopup;
        private readonly List<KeyValuePair<Rect, string>> _popupRects =
            new List<KeyValuePair<Rect, string>>();

        /// <summary>绘制会话结束时触发一次（无论提交还是取消）。</summary>
        public event EventHandler Finished;

        public SolidDrawingController(IPluginHost host)
        {
            _host = host;
        }

        // ===== 生命周期 =====

        public void Start()
        {
            _canvas = _host.GetInkCanvas();
            if (_canvas == null)
            {
                _host.ShowNotification("立体图形：当前画布不可用");
                Finish(false, null);
                return;
            }

            try
            {
                _dpiScale = Math.Max(1.0, VisualTreeHelper.GetDpi(_canvas).DpiScaleX);
            }
            catch
            {
                _dpiScale = 1.0;
            }

            // 阶段 A 保持画笔模式：用户直接用笔画底面
            _previousEditingMode = _canvas.EditingMode;

            _canvas.StrokeCollected += OnStrokeCollected;
            _canvas.PreviewMouseDown += OnMouseDown;
            _canvas.PreviewMouseMove += OnMouseMove;
            _canvas.PreviewMouseUp += OnMouseUp;
            _canvas.PreviewStylusDown += OnStylusDown;
            _canvas.PreviewStylusMove += OnStylusMove;
            _canvas.PreviewStylusUp += OnStylusUp;
            _canvas.PreviewTouchDown += OnTouchDown;
            _canvas.PreviewTouchMove += OnTouchMove;
            _canvas.PreviewTouchUp += OnTouchUp;
            _canvas.LostMouseCapture += OnCaptureLost;
            _canvas.LostStylusCapture += OnCaptureLost;
            _canvas.TouchLeave += OnCaptureLost;

            if (_host.MainWindow != null)
            {
                _host.MainWindow.PreviewKeyDown += OnPreviewKeyDown;
                _host.MainWindow.Deactivated += OnWindowDeactivated;
            }

            _host.BoardModeChanged += OnBoardModeChanged;

            EnsureTempLayer();
            _host.ShowNotification("立体图形：先画一个封闭的底面（圆或多边形，一笔）；Esc 取消");
        }

        /// <summary>静默取消（插件重启会话 / 卸载时调用）。</summary>
        public void Cancel()
        {
            Finish(false, null);
        }

        // ===== 阶段 A：底面识别 =====

        private void OnStrokeCollected(object sender, InkCanvasStrokeCollectedEventArgs e)
        {
            if (_finished || _phase != SolidPhase.DrawBase) return;
            if (e?.Stroke == null) return;

            // 取收笔的这笔识别；识别失败不打断（用户可能继续补画）
            SolidBase recognized = SolidGeometry.RecognizeBase(e.Stroke);
            if (recognized == null) return;

            _base = recognized;
            _baseStrokeCandidate = e.Stroke;

            // 把手绘笔迹替换为规整轮廓：之后生成的线稿与画布上的底面严格重合，
            // 也避免「底面是一团歪线、线稿却从歪线旁边长出来」的错位观感。
            // 替换失败（宿主版本过低）时保留原笔迹，仅按识别几何绘制。
            NormalizeBaseStroke();

            EnterPickType();
        }

        /// <summary>
        /// 用识别出的几何重建底面笔迹并替换原笔迹（一次形状识别，可撤销）。
        /// 圆底 → 透视椭圆；多边形底 → 吸附后的顶点闭合折线。
        /// </summary>
        private void NormalizeBaseStroke()
        {
            try
            {
                if (_base == null || _baseStrokeCandidate == null) return;

                // 顶点级偏差已经很小时不必替换（保留用户原本的手感）
                if (_base.IsCircle == false && _base.Polygon == null) return;

                var points = BuildBasePolyline();
                if (points == null || points.Count < 3) return;

                var stylus = new StylusPointCollection(points.Select(p => new StylusPoint(p.X, p.Y)));
                var replacement = new Stroke(stylus)
                {
                    DrawingAttributes = _baseStrokeCandidate.DrawingAttributes.Clone()
                };

                bool ok = false;
                try
                {
                    ok = _host.ReplaceStrokes(
                        new StrokeCollection { _baseStrokeCandidate },
                        new StrokeCollection { replacement });
                }
                catch { }

                if (ok)
                {
                    _baseStrokeCandidate = replacement;
                    _baseNormalized = true;
                }
            }
            catch (Exception ex)
            {
                _host.Log("立体图形：底面规整替换失败 " + ex.Message, PluginLogLevel.Warning);
            }
        }

        /// <summary>按识别出的底面几何生成闭合折线采样点（圆底用椭圆采样）。</summary>
        private List<Point> BuildBasePolyline()
        {
            var pts = new List<Point>();
            if (_base == null) return pts;

            if (_base.IsCircle)
            {
                const int segments = 96;
                for (int i = 0; i < segments; i++)
                {
                    double a = 2 * Math.PI * i / segments;
                    pts.Add(new Point(_base.Center.X + _base.Rx * Math.Cos(a),
                                      _base.Center.Y + _base.Ry * Math.Sin(a)));
                }
                pts.Add(pts[0]); // 闭合
                return pts;
            }

            if (_base.Polygon == null) return pts;
            foreach (var p in _base.Polygon) pts.Add(p);
            pts.Add(_base.Polygon[0]); // 闭合
            return pts;
        }

        // ===== 阶段 B：类型选择弹窗 =====

        private void EnterPickType()
        {
            _phase = SolidPhase.PickType;
            try { _canvas.EditingMode = InkCanvasEditingMode.None; } catch { }

            EnsureTempLayer();
            BuildTypePopup();
        }

        private void BuildTypePopup()
        {
            ClearPopup();

            var stack = new StackPanel { Orientation = Orientation.Horizontal };
            string[] options;
            if (_base.IsCircle)
            {
                options = new[] { "圆柱", "圆锥", "圆台", "球" };
            }
            else
            {
                options = BaseTypeOptions();
            }

            for (int i = 0; i < options.Length; i++)
            {
                if (i > 0) stack.Children.Add(Separator());
                stack.Children.Add(OptionButton(options[i]));
            }

            stack.Children.Add(Separator());
            stack.Children.Add(OptionButton("重画"));

            _typePopup = new Border
            {
                Background = Brushes.White,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 2, 4, 2),
                CornerRadius = new CornerRadius(2),
                Child = stack,
                IsHitTestVisible = false // 命中由宿主输入处理里的矩形检测完成（与多边形插件同模式）
            };
            Panel.SetZIndex(_typePopup, 9800);
            _tempLayer.Children.Add(_typePopup);

            // 位置：底面外接矩形右上角，向右偏移；越界时收回画布内
            _typePopup.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double left = _base.Bounds.Right + 8;
            double top = _base.Bounds.Top - 4;
            if (left + _typePopup.DesiredSize.Width > _canvas.ActualWidth - 4)
                left = Math.Max(4, _base.Bounds.Left - _typePopup.DesiredSize.Width - 8);
            if (top + _typePopup.DesiredSize.Height > _canvas.ActualHeight - 4)
                top = Math.Max(4, _canvas.ActualHeight - _typePopup.DesiredSize.Height - 4);
            if (top < 4) top = 4;
            WpfCanvas.SetLeft(_typePopup, left);
            WpfCanvas.SetTop(_typePopup, top);

            // 记录各按钮命中矩形（画布坐标）
            _popupRects.Clear();
            Point origin = new Point(left + _typePopup.Padding.Left, top + _typePopup.Padding.Top);
            double x = origin.X;
            foreach (UIElement child in stack.Children)
            {
                var fe = (FrameworkElement)child;
                double w = double.IsNaN(fe.Width) ? fe.DesiredSize.Width : fe.Width;
                double h = double.IsNaN(fe.Height) ? fe.DesiredSize.Height : fe.Height;
                string label = null;
                if (fe is Border b && b.Child is TextBlock tb) label = tb.Text;
                _popupRects.Add(new KeyValuePair<Rect, string>(new Rect(x, origin.Y, w, h), label));
                x += w + (fe.Margin.Left + fe.Margin.Right);
            }

            _host.ShowNotification("立体图形：选择要生成的类型，或点「重画」");
        }

        private static Border Separator()
        {
            return new Border
            {
                Width = 1,
                Height = 14,
                Margin = new Thickness(4, 0, 4, 0),
                Background = new SolidColorBrush(Color.FromRgb(0xDD, 0xDD, 0xDD))
            };
        }

        private static Border OptionButton(string text)
        {
            return new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(5, 2, 5, 2),
                Child = new TextBlock { Text = text, FontSize = 12, Foreground = Brushes.Black }
            };
        }

        private void ClearPopup()
        {
            if (_typePopup != null && _tempLayer != null && _tempLayer.Children.Contains(_typePopup))
                _tempLayer.Children.Remove(_typePopup);
            _typePopup = null;
            _popupRects.Clear();
        }

        private void SelectOption(string option)
        {
            if (option == "重画")
            {
                // 回到阶段 A：恢复画笔模式，底面候选作废（已规整的墨迹保留为普通笔画）
                ClearPopup();
                _base = null;
                _baseStrokeCandidate = null;
                _baseNormalized = false;
                _phase = SolidPhase.DrawBase;
                try { _canvas.EditingMode = _previousEditingMode; } catch { }
                _host.ShowNotification("立体图形：重新画底面");
                return;
            }

            switch (option)
            {
                case "圆柱": _type = SolidType.Cylinder; break;
                case "圆锥": _type = SolidType.Cone; break;
                case "圆台": _type = SolidType.Frustum; break;
                case "球": _type = SolidType.Sphere; break;
                default:
                    // 方底菜单用「长方体/正方体/四棱台/四棱锥」，其余用「n 棱柱/棱台/棱锥」
                    if (option == "长方体" || option == "正方体") _type = SolidType.Prism;
                    else if (option != null && option.EndsWith("台")) _type = SolidType.FrustumPrism;
                    else if (option != null && option.EndsWith("柱")) _type = SolidType.Prism;
                    else if (option != null && option.EndsWith("锥")) _type = SolidType.Pyramid;
                    else return;
                    break;
            }

            InitDefaultParams();
            ClearPopup();
            _phase = SolidPhase.AdjustAndCommit;
            EnsureGeometryLayer();

            if (_type == SolidType.Sphere)
            {
                // 球无需定参，直接提交
                Commit();
                return;
            }

            // 指针位置未知时（纯触摸、从未移动过）给一个合理的默认光标位置：
            // 底面中心正上方一个默认高度处，保证首次预览与默认参数一致
            double defaultCursorY = _type == SolidType.Pyramid
                ? _apex.Y
                : _base.Center.Y - _height;
            if (!_hasCursor) _lastCursor = new Point(_base.Center.X, defaultCursorY);

            _host.ShowNotification("立体图形：移动指针调整，点击提交；Esc 取消");
            UpdatePreview(_lastCursor);
        }

        // ===== 阶段 C：参数与预览 =====

        private void InitDefaultParams()
        {
            double baseWidth = Math.Max(40.0, _base.Bounds.Width);
            switch (_type)
            {
                case SolidType.Prism:
                {
                    double len = baseWidth * DefaultDepthFactor;
                    double rad = DefaultDepthAngleDeg * Math.PI / 180.0;
                    _depth = new Vector(Math.Cos(rad) * len, Math.Sin(rad) * len);
                    break;
                }
                case SolidType.Pyramid:
                    _apex = new Point(_base.Center.X, _base.Bounds.Top - baseWidth * 0.6);
                    break;
                default:
                    _height = Math.Max(MinHeight, baseWidth * DefaultHeightFactor);
                    break;
            }
        }

        private void UpdatePreview(Point cursor)
        {
            if (_base == null) return;
            _lastCursor = cursor;
            _hasCursor = true;

            double baseWidth = Math.Max(40.0, _base.Bounds.Width);
            switch (_type)
            {
                case SolidType.Prism:
                {
                    Vector d = cursor - _base.Center;
                    if (d.Length < 12.0) d = new Vector(0, -baseWidth * 0.5);
                    if (d.Length > baseWidth * 2.5) d = d * (baseWidth * 2.5 / d.Length);
                    _depth = d;
                    break;
                }
                case SolidType.Pyramid:
                    _apex = cursor;
                    break;
                case SolidType.Cylinder:
                case SolidType.Frustum:
                case SolidType.FrustumPrism:
                case SolidType.Cone:
                    _height = Math.Max(MinHeight, Math.Min(baseWidth * 3.0, _base.Center.Y - cursor.Y));
                    break;
            }

            RenderSolid();
        }

        private List<SolidEdge> BuildEdges()
        {
            switch (_type)
            {
                case SolidType.Cylinder: return SolidGeometry.BuildCylinder(_base, _height);
                case SolidType.Cone: return SolidGeometry.BuildCone(_base, _height);
                case SolidType.Frustum: return SolidGeometry.BuildFrustum(_base, _height, FrustumTopScale);
                case SolidType.Sphere: return SolidGeometry.BuildSphere(_base);
                case SolidType.Prism: return SolidGeometry.BuildPrism(_base.Polygon, _depth);
                case SolidType.FrustumPrism: return SolidGeometry.BuildPrismFrustum(_base.Polygon, _height, PrismFrustumTopScale);
                case SolidType.Pyramid: return SolidGeometry.BuildPyramid(_base.Polygon, _apex);
                default: return new List<SolidEdge>();
            }
        }

        /// <summary>
        /// 多边形底的类型选项。方底用教材说法「长方体/正方体」；其余用「n 棱柱/n 棱台/n 棱锥」。
        /// 后缀（柱/台/锥）是 SelectOption 的解析依据。
        /// </summary>
        private string[] BaseTypeOptions()
        {
            if (_base != null && _base.Sides == 4 && _base.IsRectangle)
            {
                string name = _base.IsSquare ? "正方体" : "长方体";
                return new[] { name, "四棱台", "四棱锥" };
            }
            string sides = _base == null ? "" : _base.Sides + "棱";
            return new[] { sides + "柱", sides + "台", sides + "锥" };
        }

        private void RenderSolid()
        {
            if (_geometryLayer == null || _base == null) return;
            _geometryLayer.Children.Clear();

            var brush = InkBrush();
            double thickness = StrokeThickness();

            foreach (SolidEdge edge in BuildEdges())
            {
                bool dashed = edge.Dashed || edge.Kind == SolidEdgeKind.DashedLine;
                Path path;
                switch (edge.Kind)
                {
                    case SolidEdgeKind.SolidEllipseFrontArc:
                        path = ArcPath(edge, frontArc: true, dashed: false, brush: brush, thickness: thickness);
                        break;
                    case SolidEdgeKind.DashedEllipseBackArc:
                        path = ArcPath(edge, frontArc: false, dashed: true, brush: brush, thickness: thickness);
                        break;
                    case SolidEdgeKind.SolidLine:
                    case SolidEdgeKind.DashedLine:
                        path = LinePath(edge.P1, edge.P2, brush, thickness, dashed: dashed);
                        break;
                    default: // 完整椭圆（顶面椭圆、球的赤道）
                        path = EllipsePath(edge.Center, edge.Rx, edge.Ry, brush, thickness, dashed);
                        break;
                }
                _geometryLayer.Children.Add(path);
            }
        }

        private static Path LinePath(Point p1, Point p2, Brush brush, double thickness, bool dashed)
        {
            return new Path
            {
                Data = new LineGeometry(p1, p2),
                Stroke = brush,
                StrokeThickness = thickness,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeDashArray = dashed ? new DoubleCollection(new[] { 5.0, 3.0 }) : null,
                IsHitTestVisible = false
            };
        }

        private static Path EllipsePath(Point center, double rx, double ry, Brush brush, double thickness, bool dashed)
        {
            return new Path
            {
                Data = new EllipseGeometry(center, rx, ry),
                Stroke = brush,
                StrokeThickness = thickness,
                StrokeDashArray = dashed ? new DoubleCollection(new[] { 5.0, 3.0 }) : null,
                IsHitTestVisible = false
            };
        }

        /// <summary>底椭圆的前半（屏幕下半，可见）或后半（屏幕上半，被遮挡）弧。</summary>
        private static Path ArcPath(SolidEdge edge, bool frontArc, bool dashed, Brush brush, double thickness)
        {
            double cx = edge.Center.X, cy = edge.Center.Y;
            var right = new Point(cx + edge.Rx, cy);
            var left = new Point(cx - edge.Rx, cy);

            var figure = new PathFigure { StartPoint = frontArc ? right : left, IsClosed = false };
            figure.Segments.Add(new ArcSegment
            {
                Point = frontArc ? left : right,
                Size = new Size(edge.Rx, edge.Ry),
                IsLargeArc = false,
                SweepDirection = SweepDirection.Clockwise, // 两种半弧沿屏幕顺时针方向
                RotationAngle = 0
            });

            return new Path
            {
                Data = new PathGeometry(new[] { figure }),
                Stroke = brush,
                StrokeThickness = thickness,
                StrokeDashArray = dashed ? new DoubleCollection(new[] { 5.0, 3.0 }) : null,
                IsHitTestVisible = false
            };
        }

        // ===== 提交 =====

        private void Commit()
        {
            RenderSolid();
            bool hasContent = _geometryLayer != null && _geometryLayer.Children.Count > 0;
            Finish(true, hasContent ? "立体图形：已生成（可撤销）" : null);
        }

        // ===== 输入（复用多边形插件的单源去重骨架） =====

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (_source != InputSource.None)
            {
                if (DateTime.Now < _suppressUntil) e.Handled = true;
                return;
            }
            if (DateTime.Now < _suppressUntil) { e.Handled = true; return; }
            HandleDown(InputSource.Mouse, e.GetPosition(_canvas), null, e);
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (_source != InputSource.Mouse && _source != InputSource.None) return;
            HandleMove(InputSource.Mouse, e.GetPosition(_canvas), null, e);
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (_source != InputSource.None && _source != InputSource.Mouse) return;
            HandleUp(InputSource.Mouse, e.GetPosition(_canvas), null, e);
        }

        private void OnStylusDown(object sender, StylusDownEventArgs e)
        {
            if (_source != InputSource.None) return;
            HandleDown(InputSource.Stylus, e.GetPosition(_canvas), null, e);
        }

        private void OnStylusMove(object sender, StylusEventArgs e)
        {
            if (_source != InputSource.Stylus && _source != InputSource.None) return;
            HandleMove(InputSource.Stylus, e.GetPosition(_canvas), null, e);
        }

        private void OnStylusUp(object sender, StylusEventArgs e)
        {
            if (_source != InputSource.Stylus && _source != InputSource.None) return;
            HandleUp(InputSource.Stylus, e.GetPosition(_canvas), null, e);
        }

        private void OnTouchDown(object sender, TouchEventArgs e)
        {
            if (_source != InputSource.None) return;
            HandleDown(InputSource.Touch, e.GetTouchPoint(_canvas).Position, e.TouchDevice, e);
        }

        private void OnTouchMove(object sender, TouchEventArgs e)
        {
            if (_source != InputSource.Touch || _activeTouchDevice != e.TouchDevice) return;
            HandleMove(InputSource.Touch, e.GetTouchPoint(_canvas).Position, e.TouchDevice, e);
        }

        private void OnTouchUp(object sender, TouchEventArgs e)
        {
            if (_source != InputSource.Touch || _activeTouchDevice != e.TouchDevice) return;
            HandleUp(InputSource.Touch, e.GetTouchPoint(_canvas).Position, e.TouchDevice, e);
        }

        private void HandleDown(InputSource source, Point point, TouchDevice device, RoutedEventArgs e)
        {
            _source = source;
            _pressPoint = point;
            _activeTouchDevice = device;

            if (_phase == SolidPhase.PickType)
            {
                foreach (var pair in _popupRects)
                {
                    if (pair.Key.Contains(point))
                    {
                        _pressedInsidePopup = true;
                        break;
                    }
                }
                e.Handled = _pressedInsidePopup;
                return;
            }

            if (_phase == SolidPhase.AdjustAndCommit)
            {
                e.Handled = true;
                return;
            }
        }

        private void HandleMove(InputSource source, Point point, TouchDevice device, RoutedEventArgs e)
        {
            _source = source;
            if ((DateTime.Now - _lastMoveUtc).TotalMilliseconds < MoveThrottleMilliseconds) return;
            _lastMoveUtc = DateTime.Now;

            if (_phase == SolidPhase.AdjustAndCommit)
            {
                UpdatePreview(point);
                e.Handled = true;
            }
            else
            {
                _lastCursor = point;
            }
        }

        private void HandleUp(InputSource source, Point point, TouchDevice device, RoutedEventArgs e)
        {
            _lastCursor = point;
            InputSource current = _source;
            _source = InputSource.None;
            _activeTouchDevice = null;
            _suppressUntil = DateTime.Now.AddMilliseconds(SuppressMilliseconds);

            if (_phase == SolidPhase.PickType && _pressedInsidePopup)
            {
                _pressedInsidePopup = false;
                string chosen = null;
                foreach (var pair in _popupRects)
                {
                    if (pair.Key.Contains(point)) { chosen = pair.Value; break; }
                }
                if (chosen != null) SelectOption(chosen);
                e.Handled = true;
                return;
            }

            if (_phase == SolidPhase.AdjustAndCommit && current != InputSource.None)
            {
                UpdatePreview(point);
                Commit();
                e.Handled = true;
            }
        }

        // ===== 退出 =====

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) Finish(false, "立体图形：已取消（底面墨迹已保留，可撤销规整）");
        }

        private void OnWindowDeactivated(object sender, EventArgs e)
        {
            if (!_finished) Finish(false, null);
        }

        private void OnCaptureLost(object sender, EventArgs e)
        {
            if (_source == InputSource.None && _phase != SolidPhase.DrawBase) Finish(false, null);
        }

        private void OnBoardModeChanged(object sender, BoardModeChangedEventArgs e)
        {
            // 模式切换会更换画布，立体线稿离开底面便无意义：整体取消（底面墨迹由宿主随页保存）
            if (!_finished) Finish(false, null);
        }

        private void ReleaseAllCaptures()
        {
            try { _canvas.ReleaseMouseCapture(); } catch { }
            try { _canvas.ReleaseStylusCapture(); } catch { }
            try
            {
                if (_activeTouchDevice != null) _canvas.ReleaseTouchCapture(_activeTouchDevice);
            }
            catch { }
        }

        private void Finish(bool keepGeometry, string notification)
        {
            if (_finished) return;
            _finished = true;

            try { ReleaseAllCaptures(); } catch { }

            try { _canvas.StrokeCollected -= OnStrokeCollected; } catch { }
            try { _canvas.PreviewMouseDown -= OnMouseDown; } catch { }
            try { _canvas.PreviewMouseMove -= OnMouseMove; } catch { }
            try { _canvas.PreviewMouseUp -= OnMouseUp; } catch { }
            try { _canvas.PreviewStylusDown -= OnStylusDown; } catch { }
            try { _canvas.PreviewStylusMove -= OnStylusMove; } catch { }
            try { _canvas.PreviewStylusUp -= OnStylusUp; } catch { }
            try { _canvas.PreviewTouchDown -= OnTouchDown; } catch { }
            try { _canvas.PreviewTouchMove -= OnTouchMove; } catch { }
            try { _canvas.PreviewTouchUp -= OnTouchUp; } catch { }
            try { _canvas.LostMouseCapture -= OnCaptureLost; } catch { }
            try { _canvas.LostStylusCapture -= OnCaptureLost; } catch { }
            try { _canvas.TouchLeave -= OnCaptureLost; } catch { }

            try
            {
                if (_host.MainWindow != null)
                {
                    _host.MainWindow.PreviewKeyDown -= OnPreviewKeyDown;
                    _host.MainWindow.Deactivated -= OnWindowDeactivated;
                }
            }
            catch { }

            try { _host.BoardModeChanged -= OnBoardModeChanged; } catch { }

            // 提示层与弹窗一律移除
            try
            {
                if (_tempLayer != null && _canvas.Children.Contains(_tempLayer))
                    _canvas.Children.Remove(_tempLayer);
            }
            catch { }
            _tempLayer = null;
            _typePopup = null;
            _popupRects.Clear();

            // 立体线稿：提交则整体记入插入历史（可撤销），否则移除
            try
            {
                if (_geometryLayer != null)
                {
                    bool hasContent = _geometryLayer.Children.Count > 0;
                    bool onCanvas = _canvas.Children.Contains(_geometryLayer);
                    if (keepGeometry && hasContent)
                    {
                        _host.CommitElementInsertHistory(_geometryLayer);
                    }
                    else if (onCanvas)
                    {
                        _canvas.Children.Remove(_geometryLayer);
                    }
                }
            }
            catch { }
            _geometryLayer = null;

            // 底面阶段进入过暂停画笔状态时恢复
            try
            {
                if (_phase != SolidPhase.DrawBase) _canvas.EditingMode = _previousEditingMode;
            }
            catch { }

            _suppressUntil = DateTime.Now.AddMilliseconds(SuppressMilliseconds);
            if (!string.IsNullOrEmpty(notification)) _host.ShowNotification(notification);
            else if (!keepGeometry && _baseNormalized && _phase == SolidPhase.DrawBase)
            {
                // 取消时底面已经被规整过：明确告知用户「轮廓已保留、可撤销」，避免以为笔迹丢了
                _host.ShowNotification("立体图形：已取消，规整后的底面仍保留在画布上（可撤销）");
            }
            try { Finished?.Invoke(this, EventArgs.Empty); } catch { }
        }

        // ===== 层与样式 =====

        private void EnsureTempLayer()
        {
            if (_tempLayer != null || _canvas == null) return;
            _tempLayer = new WpfCanvas { IsHitTestVisible = false };
            Panel.SetZIndex(_tempLayer, 9800);
            _canvas.Children.Add(_tempLayer);
        }

        private void EnsureGeometryLayer()
        {
            if (_geometryLayer != null || _canvas == null) return;
            _geometryLayer = new WpfCanvas { IsHitTestVisible = false };
            Panel.SetZIndex(_geometryLayer, 9300);
            _canvas.Children.Add(_geometryLayer);
        }

        private Color InkColor()
        {
            try
            {
                var da = _canvas.DefaultDrawingAttributes;
                if (da != null) return da.Color;
            }
            catch { }
            return Color.FromRgb(0x1A, 0x1A, 0x1A);
        }

        private SolidColorBrush InkBrush()
        {
            var brush = new SolidColorBrush(InkColor());
            brush.Freeze();
            return brush;
        }

        private double StrokeThickness()
        {
            try
            {
                double w = _canvas.DefaultDrawingAttributes.Width;
                if (double.IsNaN(w) || w <= 0) return 2.0;
                return Math.Max(1.5, Math.Min(w, 10.0));
            }
            catch
            {
                return 2.0;
            }
        }
    }
}
