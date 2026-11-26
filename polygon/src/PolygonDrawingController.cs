using System;
using System.Collections.Generic;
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
    /// <summary>
    /// 多边形绘制控制器：一次绘制会话的完整生命周期。
    /// 交互流程（鼠标 / 触摸 / 触控笔统一，按下只预览、松手才固定点）：
    /// ① 第一次点击固定起点，起点上方弹出无边框白底小框（圆弧 / 直线 / 虚线）；
    /// ② 依次点击后续点；线型为圆弧的段在两端落定后需再取一个中点（初始在两端正中）；
    /// ③ 点击落在起点吸附半径内时闭合多边形并结束会话；
    /// ④ 固定点为黑色、待操作/拖动中的点为白色；启用期间临时显示网格线；
    /// ⑤ 笔迹颜色实时跟随「墨迹选项」当前选中颜色；Esc / 窗口失焦取消；
    /// ⑥ 模式切换（白板 ↔ 浮动栏）时保留已画几何作为当前画布正式内容、清掉全部临时层并结束会话。
    /// </summary>
    internal sealed class PolygonDrawingController
    {
        private enum InputSource
        {
            None,
            Mouse,
            Stylus,
            Touch
        }

        private enum SegmentKind
        {
            Line,
            Dashed,
            Arc
        }

        private const double PointDiameter = 9.0;
        private const double PendingPointDiameter = 11.0;
        private const double GridStep = 40.0;
        private const double CloseSnapRadius = 14.0;
        private const double SuppressMilliseconds = 350.0;
        private const double MoveThrottleMilliseconds = 8.0;

        private readonly IPluginHost _host;
        private InkCanvas _canvas;
        private InkCanvasEditingMode _previousEditingMode;
        private bool _finished;

        // 输入去重与捕获
        private InputSource _source = InputSource.None;
        private TouchDevice _activeTouchDevice;
        private DateTime _suppressUntil = DateTime.MinValue;
        private bool _releasingCaptures;
        private bool _pressedInsidePopup;
        private DateTime _lastMoveUtc = DateTime.MinValue;
        private double _dpiScale = 1.0;

        // 取点状态
        private readonly List<Point> _points = new List<Point>();
        private readonly List<SegmentKind> _kinds = new List<SegmentKind>();
        private readonly Dictionary<int, Point> _arcMids = new Dictionary<int, Point>();
        private SegmentKind _currentKind = SegmentKind.Line;
        private bool _awaitingArcMid;
        private int _arcSegmentIndex = -1;

        // 视觉层：网格（临时）、几何（正式内容）、临时（点/预览/选项框）
        private WpfCanvas _gridOverlay;
        private WpfCanvas _geometryLayer;
        private WpfCanvas _tempLayer;
        private readonly List<UIElement> _fixedDots = new List<UIElement>();
        private Ellipse _pendingDot;
        private Path _previewPath;

        // 起点线型选项框
        private Border _kindPopup;
        private readonly List<KeyValuePair<Rect, SegmentKind>> _kindRects =
            new List<KeyValuePair<Rect, SegmentKind>>();
        private readonly List<Border> _kindButtons = new List<Border>();

        /// <summary>绘制会话结束时触发一次（无论闭合、取消还是模式切换保存）。</summary>
        public event EventHandler Finished;

        public PolygonDrawingController(IPluginHost host)
        {
            _host = host;
        }

        // ===== 生命周期 =====

        public void Start()
        {
            _canvas = _host.GetInkCanvas();
            if (_canvas == null)
            {
                _host.ShowNotification("多边形绘制：当前画布不可用");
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

            _previousEditingMode = _canvas.EditingMode;
            _canvas.EditingMode = InkCanvasEditingMode.None;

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
            _canvas.SizeChanged += OnCanvasSizeChanged;

            if (_host.MainWindow != null)
            {
                _host.MainWindow.PreviewKeyDown += OnPreviewKeyDown;
                _host.MainWindow.Deactivated += OnWindowDeactivated;
            }

            // 模式切换（白板 ↔ 浮动栏）时保存部分笔迹并结束会话，避免两个画布串内容
            _host.BoardModeChanged += OnBoardModeChanged;

            EnsureTempLayer();
            ShowGrid();
            _host.ShowNotification("多边形：点击选择起点，松开后固定；Esc 取消");
        }

        /// <summary>静默取消（插件重启会话 / 卸载时调用，不弹通知）。</summary>
        public void Cancel()
        {
            Finish(false, null);
        }

        // ===== 输入入口（鼠标 / 触控笔 / 触摸，单一来源去重） =====

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (_source != InputSource.None)
            {
                // 已由触摸/笔接管：吞掉提升出的鼠标事件
                if (DateTime.Now < _suppressUntil) e.Handled = true;
                return;
            }
            if (DateTime.Now < _suppressUntil)
            {
                e.Handled = true;
                return;
            }
            HandleDown(InputSource.Mouse, e.GetPosition(_canvas), null, e);
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            HandleMove(InputSource.Mouse, e.GetPosition(_canvas), null, e);
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            HandleUp(InputSource.Mouse, e.GetPosition(_canvas), null, e);
        }

        private void OnStylusDown(object sender, StylusDownEventArgs e)
        {
            if (_source != InputSource.None)
            {
                e.Handled = true;
                return;
            }
            HandleDown(InputSource.Stylus, e.GetPosition(_canvas), null, e);
        }

        private void OnStylusMove(object sender, StylusEventArgs e)
        {
            HandleMove(InputSource.Stylus, e.GetPosition(_canvas), null, e);
        }

        private void OnStylusUp(object sender, StylusEventArgs e)
        {
            HandleUp(InputSource.Stylus, e.GetPosition(_canvas), null, e);
        }

        private void OnTouchDown(object sender, TouchEventArgs e)
        {
            if (_source != InputSource.None)
            {
                e.Handled = true;
                return;
            }
            HandleDown(InputSource.Touch, e.GetTouchPoint(_canvas).Position, e.TouchDevice, e);
        }

        private void OnTouchMove(object sender, TouchEventArgs e)
        {
            if (_source != InputSource.Touch || !ReferenceEquals(e.TouchDevice, _activeTouchDevice)) return;
            HandleMove(InputSource.Touch, e.GetTouchPoint(_canvas).Position, e.TouchDevice, e);
        }

        private void OnTouchUp(object sender, TouchEventArgs e)
        {
            if (_source == InputSource.Touch && !ReferenceEquals(e.TouchDevice, _activeTouchDevice)) return;
            if (_source == InputSource.None)
            {
                // 触摸提升出的残留抬起：吞掉
                e.Handled = true;
                return;
            }
            if (_source != InputSource.Touch) return; // 鼠标/笔会话由各自 Up 收尾
            HandleUp(InputSource.Touch, e.GetTouchPoint(_canvas).Position, e.TouchDevice, e);
        }

        private void HandleDown(InputSource source, Point point, TouchDevice device, RoutedEventArgs e)
        {
            if (_finished) return;
            DetectWipedCanvas();
            if (_finished) return; // 画布已被清空并已收尾：本次按下不再取点

            if (_source != InputSource.None)
            {
                e.Handled = true;
                return;
            }

            // 按在线型选项框内：只进入“选项点击”状态，不开始取点
            if (IsInsideKindPopup(point))
            {
                _pressedInsidePopup = true;
                e.Handled = true;
                return;
            }

            _source = source;
            _activeTouchDevice = device;
            try
            {
                switch (source)
                {
                    case InputSource.Mouse:
                        _canvas.CaptureMouse();
                        break;
                    case InputSource.Stylus:
                        _canvas.CaptureStylus();
                        break;
                    case InputSource.Touch:
                        if (device != null) _canvas.CaptureTouch(device);
                        break;
                }
            }
            catch { }

            EnsurePendingDot();
            UpdatePendingDot(point);
            UpdatePreview(point);
            e.Handled = true;
        }

        private void HandleMove(InputSource source, Point point, TouchDevice device, RoutedEventArgs e)
        {
            if (_finished || _source != source) return;

            // 节流，避免触摸高频事件每帧重建几何
            if ((DateTime.UtcNow - _lastMoveUtc).TotalMilliseconds < MoveThrottleMilliseconds)
            {
                e.Handled = true;
                return;
            }
            _lastMoveUtc = DateTime.UtcNow;

            UpdatePendingDot(point);
            if (_awaitingArcMid)
            {
                // 拖动调整圆弧中点：实时以光标位置重绘该弧
                _arcMids[_arcSegmentIndex] = point;
                RedrawGeometry(false);
            }
            else
            {
                UpdatePreview(point);
            }
            e.Handled = true;
        }

        private void HandleUp(InputSource source, Point point, TouchDevice device, RoutedEventArgs e)
        {
            if (_finished) return;

            if (_pressedInsidePopup)
            {
                _pressedInsidePopup = false;
                e.Handled = true;
                SegmentKind? kind = GetKindAtPoint(point);
                if (kind.HasValue) SelectKind(kind.Value);
                return;
            }

            if (_source == InputSource.None)
            {
                e.Handled = true;
                return;
            }

            e.Handled = true;
            ReleaseAllCaptures();
            _source = InputSource.None;
            _activeTouchDevice = null;
            _suppressUntil = DateTime.Now.AddMilliseconds(SuppressMilliseconds);

            RemovePendingDot();
            RemovePreview();
            CommitPoint(point);
        }

        // ===== 取点与闭合 =====

        private void CommitPoint(Point point)
        {
            if (_finished) return;

            // ① 圆弧段等待中点：本次落点作为该弧的中点（拖动中已实时预览）
            if (_awaitingArcMid)
            {
                _arcMids[_arcSegmentIndex] = point;
                _awaitingArcMid = false;
                _arcSegmentIndex = -1;
                AddFixedDot(point);
                RedrawGeometry(false);
                _host.ShowNotification("圆弧中点已固定，继续选择下一个点");
                return;
            }

            // ② 落点吸附到起点：闭合多边形
            if (_points.Count >= 2 && Distance(point, _points[0]) <= CloseSnapRadius)
            {
                int closingIndex = _points.Count - 1;
                if (_kinds[closingIndex] == SegmentKind.Arc && !_arcMids.ContainsKey(closingIndex))
                {
                    // 闭合段是圆弧且尚未取中点：先给出两端正中的默认中点，要求再取一次中点
                    _arcMids[closingIndex] = Midpoint(_points[closingIndex], _points[0]);
                    _awaitingArcMid = true;
                    _arcSegmentIndex = closingIndex;
                    RedrawGeometry(false);
                    _host.ShowNotification("圆弧：请点击调整中点，随后再次点击起点闭合");
                    return;
                }
                RedrawGeometry(true);
                _host.ShowNotification("多边形已闭合");
                Finish(true, null);
                return;
            }

            // ③ 固定普通点
            bool isFirst = _points.Count == 0;
            _points.Add(point);
            _kinds.Add(_currentKind);
            AddFixedDot(point);

            if (isFirst)
            {
                ShowKindPopup(point);
                _host.ShowNotification("多边形：选择线型，然后点击下一个点（松开后固定）");
                RedrawGeometry(false);
                return;
            }

            // ④ 新完成的段是圆弧：进入中点选取（默认位置为两端正中）
            int completedIndex = _points.Count - 2;
            if (_kinds[completedIndex] == SegmentKind.Arc && !_arcMids.ContainsKey(completedIndex))
            {
                _arcMids[completedIndex] = Midpoint(_points[completedIndex], _points[completedIndex + 1]);
                _awaitingArcMid = true;
                _arcSegmentIndex = completedIndex;
                RedrawGeometry(false);
                _host.ShowNotification("圆弧：请点击调整中点（默认在两端正中）");
                return;
            }

            RedrawGeometry(false);
        }

        private void SelectKind(SegmentKind kind)
        {
            if (_finished) return;
            _currentKind = kind;
            // 应用于“从最后一点出发的下一段”
            if (_points.Count > 0 && _points.Count - 1 < _kinds.Count)
            {
                _kinds[_points.Count - 1] = kind;
                RedrawGeometry(false);
            }
            UpdateKindHighlight();
            _host.ShowNotification("下一段线型：" + KindName(kind));
        }

        private static string KindName(SegmentKind kind)
        {
            switch (kind)
            {
                case SegmentKind.Arc: return "圆弧";
                case SegmentKind.Dashed: return "虚线";
                default: return "直线";
            }
        }

        // ===== 输入收尾与系统事件 =====

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Finish(false, "多边形绘制：已取消");
        }

        private void OnWindowDeactivated(object sender, EventArgs e)
        {
            if (!_finished) Finish(false, null);
        }

        private void OnCaptureLost(object sender, EventArgs e)
        {
            // 主动释放捕获会同步派发 Lost*Capture，不能误判为中断
            if (_releasingCaptures || _finished || _source == InputSource.None) return;
            Finish(false, null);
        }

        private void OnBoardModeChanged(object sender, BoardModeChangedEventArgs e)
        {
            if (_finished) return;
            // 模式切换发生在宿主 SaveStrokes 之前：此时保留几何即等于把部分笔迹
            // 存入旧画布基线，临时层全部移除保证不进入基线、也不残留到新画布
            bool hasGeometry = _geometryLayer != null && _geometryLayer.Children.Count > 0;
            Finish(true, hasGeometry ? "多边形：已保存部分图形" : null);
        }

        /// <summary>
        /// 画布被整体清空（清屏 / 翻页 / 模式切换的 ClearStrokes）后本会话的图层已不在树上：
        /// 静默结束会话，避免后续取点画进错误的画布。
        /// </summary>
        private void DetectWipedCanvas()
        {
            bool tempGone = _tempLayer != null && _tempLayer.Parent == null;
            bool geometryGone = _geometryLayer != null && _geometryLayer.Parent == null;
            if (tempGone || geometryGone)
            {
                Finish(false, null);
            }
        }

        private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e)
        {
            RebuildGrid();
        }

        // ===== 临时网格线 =====

        private void ShowGrid()
        {
            try
            {
                _gridOverlay = new WpfCanvas
                {
                    Width = Math.Max(1.0, _canvas.ActualWidth),
                    Height = Math.Max(1.0, _canvas.ActualHeight),
                    ClipToBounds = true,
                    IsHitTestVisible = false
                };
                Panel.SetZIndex(_gridOverlay, 9000);
                _canvas.Children.Add(_gridOverlay);
                RebuildGrid();
            }
            catch { }
        }

        private void RebuildGrid()
        {
            if (_gridOverlay == null) return;
            try
            {
                _gridOverlay.Width = Math.Max(1.0, _canvas.ActualWidth);
                _gridOverlay.Height = Math.Max(1.0, _canvas.ActualHeight);
                _gridOverlay.Children.Clear();

                // 网格线颜色按画布底色亮度推导（浅底深线、深底线亮），保证两种底色都可见
                Color background = _host.CanvasBackgroundColor;
                double luminance = 0.299 * background.R + 0.587 * background.G + 0.114 * background.B;
                bool light = luminance >= 128;
                var brush = new SolidColorBrush(light
                    ? Color.FromArgb(40, 0, 0, 0)
                    : Color.FromArgb(50, 255, 255, 255));
                brush.Freeze();

                double width = _gridOverlay.Width;
                double height = _gridOverlay.Height;
                for (double x = 0; x <= width; x += GridStep)
                {
                    _gridOverlay.Children.Add(new Line
                    {
                        X1 = x,
                        Y1 = 0,
                        X2 = x,
                        Y2 = height,
                        Stroke = brush,
                        StrokeThickness = 1.0,
                        IsHitTestVisible = false
                    });
                }
                for (double y = 0; y <= height; y += GridStep)
                {
                    _gridOverlay.Children.Add(new Line
                    {
                        X1 = 0,
                        Y1 = y,
                        X2 = width,
                        Y2 = y,
                        Stroke = brush,
                        StrokeThickness = 1.0,
                        IsHitTestVisible = false
                    });
                }
            }
            catch { }
        }

        private void HideGrid()
        {
            try
            {
                if (_gridOverlay != null && _canvas != null && _canvas.Children.Contains(_gridOverlay))
                {
                    _canvas.Children.Remove(_gridOverlay);
                }
                if (_canvas != null) _canvas.SizeChanged -= OnCanvasSizeChanged;
            }
            catch { }
            _gridOverlay = null;
        }

        // ===== 图层管理 =====

        private void EnsureTempLayer()
        {
            if (_tempLayer != null || _canvas == null) return;
            _tempLayer = new WpfCanvas { IsHitTestVisible = false };
            Panel.SetZIndex(_tempLayer, 9500);
            _canvas.Children.Add(_tempLayer);
        }

        private void EnsureGeometryLayer()
        {
            if (_geometryLayer != null || _canvas == null) return;
            _geometryLayer = new WpfCanvas { IsHitTestVisible = false };
            Panel.SetZIndex(_geometryLayer, 9300);
            _canvas.Children.Add(_geometryLayer);
        }

        // ===== 点标记 =====

        private void AddFixedDot(Point p)
        {
            EnsureTempLayer();
            // 固定点：黑色填充 + 白色描边（深浅底色下均可见）
            var dot = new Ellipse
            {
                Width = PointDiameter,
                Height = PointDiameter,
                Fill = Brushes.Black,
                Stroke = Brushes.White,
                StrokeThickness = 1.0,
                IsHitTestVisible = false
            };
            WpfCanvas.SetLeft(dot, p.X - PointDiameter / 2);
            WpfCanvas.SetTop(dot, p.Y - PointDiameter / 2);
            _tempLayer.Children.Add(dot);
            _fixedDots.Add(dot);
        }

        private void EnsurePendingDot()
        {
            if (_pendingDot != null) return;
            EnsureTempLayer();
            // 待操作/拖动中的点：白色填充 + 黑色描边
            _pendingDot = new Ellipse
            {
                Width = PendingPointDiameter,
                Height = PendingPointDiameter,
                Fill = Brushes.White,
                Stroke = Brushes.Black,
                StrokeThickness = 1.5,
                IsHitTestVisible = false
            };
            _tempLayer.Children.Add(_pendingDot);
        }

        private void UpdatePendingDot(Point p)
        {
            if (_pendingDot == null) return;
            WpfCanvas.SetLeft(_pendingDot, p.X - PendingPointDiameter / 2);
            WpfCanvas.SetTop(_pendingDot, p.Y - PendingPointDiameter / 2);
        }

        private void RemovePendingDot()
        {
            if (_pendingDot != null && _tempLayer != null && _tempLayer.Children.Contains(_pendingDot))
            {
                _tempLayer.Children.Remove(_pendingDot);
            }
            _pendingDot = null;
        }

        // ===== 拖动预览（从最后固定点到光标） =====

        private void UpdatePreview(Point cursor)
        {
            EnsureTempLayer();
            if (_points.Count == 0) return;
            if (_previewPath == null)
            {
                _previewPath = new Path
                {
                    IsHitTestVisible = false,
                    StrokeThickness = StrokeThickness(),
                    StrokeLineJoin = PenLineJoin.Round
                };
                _tempLayer.Children.Add(_previewPath);
            }

            Point from = _points[_points.Count - 1];
            SegmentKind kind = _kinds[_kinds.Count - 1];
            _previewPath.Stroke = InkBrush();
            _previewPath.StrokeThickness = StrokeThickness();
            _previewPath.StrokeDashArray = kind == SegmentKind.Dashed
                ? new DoubleCollection(new[] { 5.0, 3.0 })
                : null;
            _previewPath.Data = kind == SegmentKind.Arc
                ? BuildArcGeometry(from, Midpoint(from, cursor), cursor)
                : new LineGeometry(from, cursor);
        }

        private void RemovePreview()
        {
            if (_previewPath != null && _tempLayer != null && _tempLayer.Children.Contains(_previewPath))
            {
                _tempLayer.Children.Remove(_previewPath);
            }
            _previewPath = null;
        }

        // ===== 起点线型选项框（无边框、白底） =====

        private void ShowKindPopup(Point start)
        {
            try
            {
                EnsureTempLayer();
                _kindButtons.Clear();
                _kindRects.Clear();

                var stack = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (SegmentKind kind in new[] { SegmentKind.Arc, SegmentKind.Line, SegmentKind.Dashed })
                {
                    var button = new Border
                    {
                        Background = Brushes.Transparent,
                        Padding = new Thickness(5, 2, 5, 2),
                        Child = new TextBlock
                        {
                            Text = KindName(kind),
                            FontSize = 12,
                            Foreground = Brushes.Black
                        },
                        Tag = kind
                    };
                    _kindButtons.Add(button);
                    stack.Children.Add(button);
                }

                _kindPopup = new Border
                {
                    Background = Brushes.White,
                    BorderThickness = new Thickness(0), // 无边框、白底
                    Padding = new Thickness(4, 2, 4, 2),
                    CornerRadius = new CornerRadius(2),
                    Child = stack,
                    IsHitTestVisible = false // 命中由画布 Preview 事件按坐标手算（鼠标/触摸统一）
                };
                Panel.SetZIndex(_kindPopup, 9700);
                _tempLayer.Children.Add(_kindPopup);
                PositionKindPopup(start);
                UpdateKindHighlight();
            }
            catch { }
        }

        private void PositionKindPopup(Point start)
        {
            if (_kindPopup == null) return;
            try
            {
                _kindPopup.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double width = _kindPopup.DesiredSize.Width;
                double height = _kindPopup.DesiredSize.Height;
                double canvasWidth = _canvas.ActualWidth;
                double left = start.X - width / 2;
                if (left < 0) left = 0;
                if (left + width > canvasWidth) left = Math.Max(0, canvasWidth - width);
                double top = start.Y - height - 12 * _dpiScale;
                if (top < 0) top = 0;
                WpfCanvas.SetLeft(_kindPopup, left);
                WpfCanvas.SetTop(_kindPopup, top);

                // 按钮命中矩形（水平依次排列）
                _kindRects.Clear();
                double x = left + _kindPopup.Padding.Left;
                double y = top + _kindPopup.Padding.Top;
                foreach (Border button in _kindButtons)
                {
                    button.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    double bw = button.DesiredSize.Width;
                    double bh = button.DesiredSize.Height;
                    _kindRects.Add(new KeyValuePair<Rect, SegmentKind>(
                        new Rect(x, y, bw, bh), (SegmentKind)button.Tag));
                    x += bw;
                }
            }
            catch { }
        }

        private bool IsInsideKindPopup(Point p)
        {
            return GetKindAtPoint(p).HasValue;
        }

        private SegmentKind? GetKindAtPoint(Point p)
        {
            foreach (var pair in _kindRects)
            {
                if (pair.Key.Contains(p)) return pair.Value;
            }
            return null;
        }

        private void UpdateKindHighlight()
        {
            foreach (Border button in _kindButtons)
            {
                if (!(button.Tag is SegmentKind)) continue;
                bool selected = (SegmentKind)button.Tag == _currentKind;
                button.Background = selected
                    ? new SolidColorBrush(Color.FromRgb(216, 234, 255))
                    : Brushes.Transparent;
            }
        }

        // ===== 几何绘制（正式内容，颜色实时跟随墨迹选项） =====

        /// <summary>当前墨迹颜色：直接读宿主画布的 DefaultDrawingAttributes（含主题/自定义色/透明度）。</summary>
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

        /// <summary>线宽跟随当前笔宽并夹在合理区间（荧光笔的 30+ 宽度不适合轮廓线）。</summary>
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

        private void RedrawGeometry(bool closed)
        {
            if (_finished) return;
            if (_points.Count < 2 && !closed) return;

            EnsureGeometryLayer();
            _geometryLayer.Children.Clear();

            // 圆弧中点正在调整“最后一段→起点”时，以闭合形态实时预览
            bool drawClosed = closed || (_awaitingArcMid && _arcSegmentIndex == _points.Count - 1);
            int segmentCount = drawClosed ? _points.Count : _points.Count - 1;
            if (segmentCount <= 0) return;

            var brush = InkBrush();
            double thickness = StrokeThickness();

            for (int i = 0; i < segmentCount; i++)
            {
                Point from = _points[i];
                Point to = (drawClosed && i == _points.Count - 1) ? _points[0] : _points[i + 1];
                SegmentKind kind = i < _kinds.Count ? _kinds[i] : SegmentKind.Line;

                Geometry geometry;
                if (kind == SegmentKind.Arc)
                {
                    Point mid;
                    if (!_arcMids.TryGetValue(i, out mid)) mid = Midpoint(from, to);
                    geometry = BuildArcGeometry(from, mid, to);
                }
                else
                {
                    geometry = new LineGeometry(from, to);
                }

                var path = new Path
                {
                    Data = geometry,
                    Stroke = brush,
                    StrokeThickness = thickness,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeDashArray = kind == SegmentKind.Dashed
                        ? new DoubleCollection(new[] { 5.0, 3.0 })
                        : null,
                    IsHitTestVisible = false
                };
                _geometryLayer.Children.Add(path);
            }
        }

        /// <summary>过三点（起点、中点、终点）的圆弧；三点共线时退化为直线。</summary>
        private static Geometry BuildArcGeometry(Point a, Point mid, Point b)
        {
            double x = a.X, y = a.Y;
            double x2 = mid.X, y2 = mid.Y;
            double x3 = b.X, y3 = b.Y;

            double denom = 2.0 * (x * (y3 - y2) + x3 * (y2 - y) + x2 * (y - y3));
            if (Math.Abs(denom) < 0.0001) return new LineGeometry(a, b);

            double sq1 = x * x + y * y;
            double sq2 = x3 * x3 + y3 * y3;
            double sq3 = x2 * x2 + y2 * y2;
            double cx = (sq1 * (y3 - y2) + sq2 * (y2 - y) + sq3 * (y - y3)) / denom;
            double cy = (sq1 * (x2 - x3) + sq2 * (x - x2) + sq3 * (x3 - x)) / denom;
            double radius = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
            if (double.IsNaN(radius) || double.IsInfinity(radius) || radius > 100000.0)
                return new LineGeometry(a, b);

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
            bool clockwise = normalize(angleMid - angleStart) <= sweepToEnd + 1e-6;
            double sweep = clockwise ? sweepToEnd : normalize(angleStart - angleEnd);

            var figure = new PathFigure { StartPoint = a, IsClosed = false };
            figure.Segments.Add(new ArcSegment
            {
                Point = b,
                Size = new Size(radius, radius),
                IsLargeArc = sweep > Math.PI,
                SweepDirection = clockwise ? SweepDirection.Clockwise : SweepDirection.Counterclockwise,
                RotationAngle = 0
            });
            return new PathGeometry(new[] { figure });
        }

        // ===== 收尾 =====

        private void ReleaseAllCaptures()
        {
            _releasingCaptures = true;
            try { _canvas.ReleaseMouseCapture(); } catch { }
            try { _canvas.ReleaseStylusCapture(); } catch { }
            try
            {
                if (_activeTouchDevice != null) _canvas.ReleaseTouchCapture(_activeTouchDevice);
            }
            catch { }
            _releasingCaptures = false;
        }

        /// <summary>
        /// 结束会话并退出多边形临时状态。
        /// keepGeometry=true：保留已画几何作为画布正式内容并记入撤销历史（闭合 / 模式切换保存）；
        /// keepGeometry=false：整体丢弃（Esc / 失焦 / 取消）。
        /// </summary>
        private void Finish(bool keepGeometry, string notification)
        {
            if (_finished) return;
            _finished = true;

            try { ReleaseAllCaptures(); } catch { }

            try
            {
                _canvas.PreviewMouseDown -= OnMouseDown;
                _canvas.PreviewMouseMove -= OnMouseMove;
                _canvas.PreviewMouseUp -= OnMouseUp;
                _canvas.PreviewStylusDown -= OnStylusDown;
                _canvas.PreviewStylusMove -= OnStylusMove;
                _canvas.PreviewStylusUp -= OnStylusUp;
                _canvas.PreviewTouchDown -= OnTouchDown;
                _canvas.PreviewTouchMove -= OnTouchMove;
                _canvas.PreviewTouchUp -= OnTouchUp;
                _canvas.LostMouseCapture -= OnCaptureLost;
                _canvas.LostStylusCapture -= OnCaptureLost;
                _canvas.TouchLeave -= OnCaptureLost;
            }
            catch { }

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

            // 临时层（点标记 / 预览 / 选项框）与网格一律移除，绝不进入画布存档基线
            try
            {
                if (_tempLayer != null && _canvas.Children.Contains(_tempLayer))
                {
                    _canvas.Children.Remove(_tempLayer);
                }
            }
            catch { }
            _tempLayer = null;
            _pendingDot = null;
            _previewPath = null;
            _fixedDots.Clear();
            _kindPopup = null;
            _kindButtons.Clear();
            _kindRects.Clear();

            try { HideGrid(); } catch { }

            // 正式几何：保留则记一次插入历史（供撤销）；否则整体移除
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

            // 退出临时状态：恢复进入前的画笔编辑模式
            try { _canvas.EditingMode = _previousEditingMode; } catch { }

            _source = InputSource.None;
            _activeTouchDevice = null;
            _suppressUntil = DateTime.Now.AddMilliseconds(SuppressMilliseconds);

            if (!string.IsNullOrEmpty(notification)) _host.ShowNotification(notification);
            try { Finished?.Invoke(this, EventArgs.Empty); } catch { }
        }

        // ===== 小工具 =====

        private static double Distance(Point a, Point b)
        {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static Point Midpoint(Point a, Point b)
        {
            return new Point((a.X + b.X) / 2.0, (a.Y + b.Y) / 2.0);
        }
    }
}
