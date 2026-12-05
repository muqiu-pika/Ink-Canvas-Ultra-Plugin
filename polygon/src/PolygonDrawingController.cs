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
            Arc
        }

        private const double PointDiameter = 9.0;
        private const double PendingPointDiameter = 11.0;
        private const double GridStep = 40.0;
        private const double CloseSnapRadius = 14.0;
        private const double ArcMidHandleDiameter = 13.0;
        private const double ArcMidGrabRadius = 22.0;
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
        /// <summary>最近一次鼠标/笔位置：线型选项框生成时据此决定摆在哪一侧。</summary>
        private Point _lastCursor;
        /// <summary>线型选项框锚点（最后一个已固定的点）。</summary>
        private Point _popupAnchor;

        // 取点状态
        private readonly List<Point> _points = new List<Point>();
        private readonly List<SegmentKind> _kinds = new List<SegmentKind>();
        /// <summary>虚线段索引集合：与线型（直线/圆弧）独立，虚线是个开关而非一种线型。</summary>
        private readonly HashSet<int> _dashedSegments = new HashSet<int>();
        private readonly Dictionary<int, Point> _arcMids = new Dictionary<int, Point>();
        private SegmentKind _currentKind = SegmentKind.Line;
        /// <summary>下一段是否画虚线（虚线开关状态），独立于直线/圆弧。</summary>
        private bool _currentDashed;
        private bool _awaitingArcMid;
        private int _arcSegmentIndex = -1;
        /// <summary>是否正抓住圆弧中点手柄拖动。</summary>
        private bool _draggingArcMid;
        /// <summary>按下已判定为"点起点闭合"：Up 阶段执行闭合（一次点击即闭合）。</summary>
        private bool _closeOnUp;

        // 视觉层：网格（临时）、几何（正式内容）、临时（点/预览/选项框）
        private WpfCanvas _gridOverlay;
        private WpfCanvas _geometryLayer;
        private WpfCanvas _tempLayer;
        private readonly List<UIElement> _fixedDots = new List<UIElement>();
        private Ellipse _pendingDot;
        /// <summary>圆弧中点手柄：确定终点后固定在弧上，用户抓住它拖动调整弧度。</summary>
        private Ellipse _arcMidHandle;
        private Path _previewPath;

        // 起点线型选项框
        private Border _kindPopup;
        private readonly List<KeyValuePair<Rect, SegmentKind>> _kindRects =
            new List<KeyValuePair<Rect, SegmentKind>>();
        private readonly List<Border> _kindButtons = new List<Border>();

        // 夹角 / 圆心角提示（只读显示，不参与命中）
        private Border _angleBadge;
        private TextBlock _angleText;

        // 定长模式：每段按首段长度绘制，闭合偏差过大时自动修正为正多边形
        private bool _fixedSideLength;
        private Border _fixedToggleButton;
        private Rect _fixedToggleRect = Rect.Empty;

        // 虚线开关：独立控制下一段（直线或圆弧）是否画成虚线
        private Border _dashToggleButton;
        private Rect _dashToggleRect = Rect.Empty;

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
            // 抑制宿主触摸/笔的墨迹预览层，避免拖动取点时同时画出真墨迹
            try { _host.SetInkPreviewSuppressed(true); } catch { }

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
            _host.ShowNotification(_fixedSideLength
                ? "多边形：定长已开启，点击选择起点；Esc 取消"
                : "多边形：点击选择起点，松开后固定；Esc 取消");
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

            // 闭合意图（点起点）必须绕过抬笔后的抑制窗口：
            // 画完最后一段圆弧（拖中点、松手）会设置抑制窗口，紧接着点起点闭合若落在窗口内，
            // 第一次点击会被吞掉（HandleDown 根本不被调用），表现为"第一次闭合无效、第二次才闭合"。
            Point p = e.GetPosition(_canvas);
            bool closeIntent = _points.Count >= 2 && Distance(p, _points[0]) <= CloseSnapRadius;

            if (DateTime.Now < _suppressUntil && !closeIntent)
            {
                e.Handled = true;
                return;
            }
            HandleDown(InputSource.Mouse, p, null, e);
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            _lastCursor = e.GetPosition(_canvas);
            HandleMove(InputSource.Mouse, _lastCursor, null, e);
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
            _lastCursor = e.GetPosition(_canvas);
            HandleMove(InputSource.Stylus, _lastCursor, null, e);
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
            _lastCursor = e.GetTouchPoint(_canvas).Position;
            HandleMove(InputSource.Touch, _lastCursor, e.TouchDevice, e);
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

            // ===== 闭合优先（排在选项框命中与圆弧中点手柄之上的最高优先级）=====
            // 只要有 >=2 个顶点、且按在起点附近，就一定要闭合，且一次点击即闭合：
            //   ① 正在调整某段圆弧中点 → 用当前中点定稿（不留"点起点毫无反应"的死角）；
            //   ② 闭合段是圆弧且尚无中点 → 用默认中点画出最终弧；
            //   ③ Up 阶段收尾闭合（ClosePolygon），Down 阶段即锁定闭合意图。
            // 小图形上起点可能离弧中点手柄/选项框很近：闭合必须赢，
            // 否则点起点会被误当成"拖中点/点按钮"，导致永远无法闭合或要点两次。
            if (_points.Count >= 2 && Distance(point, _points[0]) <= CloseSnapRadius)
            {
                if (_awaitingArcMid)
                {
                    if (_arcSegmentIndex >= 0 && !_arcMids.ContainsKey(_arcSegmentIndex))
                    {
                        int seg = _arcSegmentIndex;
                        Point a = _points[seg];
                        Point b = seg + 1 < _points.Count ? _points[seg + 1] : _points[0];
                        _arcMids[seg] = DefaultArcMid(a, b);
                    }
                    _awaitingArcMid = false;
                    _arcSegmentIndex = -1;
                    _draggingArcMid = false;
                    RemoveArcMidHandle();
                }
                RemovePendingDot();
                RemovePreview();
                HideAngleBadge();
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
                _closeOnUp = true;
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

            Point target = ConstrainPoint(point);
            if (_awaitingArcMid)
            {
                // 圆弧中点阶段：必须抓住中点手柄才进入拖动；点别处不落点、不新建点。
                // 弧已按默认中点显示为最终样式，用户看到的是"抓住弧上的中点拖动"。
                Point mid = _arcMids.ContainsKey(_arcSegmentIndex)
                    ? _arcMids[_arcSegmentIndex] : target;
                if (Distance(point, mid) <= ArcMidGrabRadius)
                {
                    _draggingArcMid = true;
                    MoveArcMidHandle(mid);
                }
                EnsurePendingDot();
                UpdatePendingDot(mid);
                RemovePreview();
                UpdateArcCentralAngle();
            }
            else
            {
                EnsurePendingDot();
                UpdatePendingDot(target);
                // 按下时立即显示预览线（鼠标按住 / 触摸按下 = 同一语义）
                UpdatePreview(target);
            }
            e.Handled = true;
        }

        private void HandleMove(InputSource source, Point point, TouchDevice device, RoutedEventArgs e)
        {
            if (_finished) return;

            bool pressed = _source != InputSource.None; // 是否处于按住拖动状态

            // 中点阶段：抓住手柄后拖动，实时更新中点与弧。
            // 必须只处理发起拖动的那一路输入：触摸会同时提升出 MouseMove，
            // 若不加 source 检查，两条事件流会用不同坐标交错更新中点，
            // 表现为“墨迹预览 + 实时弧”同时出现。
            if (_draggingArcMid)
            {
                e.Handled = true;
                if (_source != source) return;
                if ((DateTime.UtcNow - _lastMoveUtc).TotalMilliseconds < MoveThrottleMilliseconds)
                    return;
                _lastMoveUtc = DateTime.UtcNow;
                _arcMids[_arcSegmentIndex] = point;
                MoveArcMidHandle(point);
                UpdatePendingDot(point);
                // 中点调整期间必须清掉“最后一点→光标”的预览线，
                // 否则它会和弧的弦几乎重合，表现为同时出现“弧 + 直线”，调完中点才消失。
                RemovePreview();
                RedrawGeometry(false);
                UpdateArcCentralAngle();
                return;
            }

            // 未按下的 hover：只移动落点圆点，不显示/更新预览线。
            if (!pressed)
            {
                if (_awaitingArcMid) RemovePreview();   // 中点阶段不保留任何预览直线
                UpdatePendingDot(ConstrainPoint(point));
                // 选项框位置固定在生成时算好的位置：hover 不重定位，
                // 否则框会跟着鼠标躲，用户永远点不到按钮。
                e.Handled = true;
                return;
            }

            if (_source != source) return;

            // 闭合手势（点起点）进行中：不画"最后一点→光标"预览线、不弹夹角标签
            if (_closeOnUp)
            {
                e.Handled = true;
                return;
            }

            // 节流，避免触摸高频事件每帧重建几何
            if ((DateTime.UtcNow - _lastMoveUtc).TotalMilliseconds < MoveThrottleMilliseconds)
            {
                e.Handled = true;
                return;
            }
            _lastMoveUtc = DateTime.UtcNow;

            Point target = ConstrainPoint(point);
            UpdatePendingDot(target);
            if (_awaitingArcMid)
            {
                // 中点阶段但未抓住手柄：不落点、不画线
                RemovePreview();
            }
            else
            {
                UpdatePreview(target);
                UpdateStraightAngle(target);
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
                if (_dashToggleRect.Contains(point))
                {
                    ToggleDashed();
                    return;
                }
                if (_fixedToggleRect.Contains(point))
                {
                    ToggleFixedSideLength();
                    return;
                }
                SegmentKind? kind = GetKindAtPoint(point);
                if (kind.HasValue) SelectKind(kind.Value);
                return;
            }

            // 闭合手势（Down 阶段已锁定"点起点闭合"）：Up 阶段收尾，一次点击即闭合
            if (_closeOnUp)
            {
                _closeOnUp = false;
                InputSource cf = _source;
                _source = InputSource.None;
                _activeTouchDevice = null;
                ReleaseAllCaptures();
                if (cf == InputSource.None) return;
                _suppressUntil = DateTime.Now.AddMilliseconds(SuppressMilliseconds);
                _awaitingArcMid = false;
                _arcSegmentIndex = -1;
                _draggingArcMid = false;
                RemoveArcMidHandle();
                RemovePendingDot();
                RemovePreview();
                HideAngleBadge();
                ClosePolygon();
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

            // 抓住圆弧中点拖动后松手：固定中点，不落新点
            if (_draggingArcMid)
            {
                _draggingArcMid = false;
                _arcMids[_arcSegmentIndex] = point;
                _awaitingArcMid = false;
                int finishedIndex = _arcSegmentIndex;
                _arcSegmentIndex = -1;
                RemoveArcMidHandle();
                RemovePendingDot();
                RemovePreview();
                HideAngleBadge();

                // 闭合段圆弧（"最后一段→起点"）调完中点松手即闭合：
                // 不能退回"继续选点 + 再点一次起点"，否则松手后图形重新张开，
                // 表现为"第一次闭合无效、第二次才显示闭合"。
                if (finishedIndex >= 0 && finishedIndex == _points.Count - 1)
                {
                    ClosePolygon();
                    return;
                }

                RedrawGeometry(false);
                ShowKindPopup(_points.Count > 0 ? _points[_points.Count - 1] : point);
                _host.ShowNotification("圆弧中点已固定，继续选择下一个点");
                return;
            }

            // 中点阶段但没抓住手柄：松手也不落点
            if (_awaitingArcMid)
            {
                e.Handled = true;
                return;
            }

            RemovePendingDot();
            RemovePreview();
            HideAngleBadge();
            // 原始落点用于判断闭合，约束后的点用于实际落点
            CommitPoint(ConstrainPoint(point), point);
        }

        // ===== 取点与闭合 =====

        private void CommitPoint(Point point, Point rawPoint)
        {
            if (_finished) return;

            // ① 圆弧段等待中点：正常已由 HandleUp 的手柄拖动 / 闭合路径处理；这里作为兜底，
            // 若仍有落点进来，固定中点并继续。
            if (_awaitingArcMid)
            {
                _arcMids[_arcSegmentIndex] = point;
                _awaitingArcMid = false;
                _arcSegmentIndex = -1;
                _draggingArcMid = false;
                RemoveArcMidHandle();
                RemovePendingDot();
                ShowKindPopup(_points.Count > 0 ? _points[_points.Count - 1] : point);
                RedrawGeometry(false);
                _host.ShowNotification("圆弧中点已固定，继续选择下一个点");
                return;
            }

            // ② 落点吸附到起点：闭合多边形（用原始落点判断，定长约束不应影响闭合判定）
            // 一次点击即闭合：闭合段是圆弧时用默认/已调中点直接画出最终弧，
            // 不再插入"先调中点、再点一次起点"的第二步（那是"第一次闭合无效"的根源）。
            if (_points.Count >= 2 && Distance(rawPoint, _points[0]) <= CloseSnapRadius)
            {
                ClosePolygon();
                return;
            }

            // ③ 固定普通点
            bool isFirst = _points.Count == 0;
            int newIndex = _points.Count;
            _points.Add(point);
            _kinds.Add(_currentKind);
            // 该段的虚线状态取自"下一段"开关（可能在取这个点之前就切好了）
            if (_currentDashed) _dashedSegments.Add(newIndex);
            else _dashedSegments.Remove(newIndex);
            AddFixedDot(point);
            // 线型选项框始终跟随「最后一个已固定的点」，画长边时随手切换下一段线型
            ShowKindPopup(point);

            if (isFirst)
            {
                _host.ShowNotification("多边形：选择线型，然后点击下一个点（松开后固定）");
                RedrawGeometry(false);
                return;
            }

            // ④ 新完成的段是圆弧：立即以默认中点画出最终样式，显示中点手柄等待拖动调整
            int completedIndex = _points.Count - 2;
            if (_kinds[completedIndex] == SegmentKind.Arc && !_arcMids.ContainsKey(completedIndex))
            {
                BeginArcMidAdjust(completedIndex, _points[completedIndex], _points[completedIndex + 1],
                    "圆弧：拖动弧上的中点手柄调整弧度，松手后继续选下一个点");
                return;
            }

            RedrawGeometry(false);
        }

        /// <summary>
        /// 执行闭合（所有"点起点闭合"路径共用）：闭合段是圆弧且尚无中点时用默认中点画出最终弧，
        /// 定长模式下末段回不到起点时自动修正为正多边形，随后以闭合形态定稿并结束会话。
        /// 保证任意入口都只需要一次闭合动作。
        /// </summary>
        private void ClosePolygon()
        {
            if (_finished) return;
            if (_points.Count < 2)
            {
                Finish(true, null);
                return;
            }

            int closingIndex = _points.Count - 1;
            if (closingIndex < _kinds.Count
                && _kinds[closingIndex] == SegmentKind.Arc && !_arcMids.ContainsKey(closingIndex))
            {
                _arcMids[closingIndex] = DefaultArcMid(_points[closingIndex], _points[0]);
            }

            // 定长模式：最后一笔回不到起点（与首段长度不符）时，自动修正为正多边形
            bool corrected = false;
            if (_fixedSideLength)
            {
                double side = Distance(_points[0], _points[1]);
                double closing = Distance(_points[closingIndex], _points[0]);
                double tolerance = Math.Max(2.5, side * 0.06);
                if (side > 0.001 && Math.Abs(closing - side) > tolerance)
                {
                    corrected = RebuildAsRegularPolygon();
                }
            }

            RedrawGeometry(true);
            _host.ShowNotification(corrected
                ? "已修正为正 " + _points.Count + " 边形并闭合"
                : "多边形已闭合");
            Finish(true, null);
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
            // 画布本身已有网格线（白板模式开启了方格/横线/四线格）时不再叠加临时网格：
            // 双重网格会干扰取点判断，且视觉上杂乱。
            if (CanvasGridAvailable()) return;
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

        /// <summary>宿主画布当前是否已有网格线（宿主版本过低时按"没有"处理，保持原有临时网格）。</summary>
        private bool CanvasGridAvailable()
        {
            try { return _host.IsCanvasGridVisible; }
            catch { return false; }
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

        // ===== 圆弧中点手柄 =====

        /// <summary>进入圆弧中点调整：设默认中点、以最终样式画弧、显示中点手柄等待抓取。</summary>
        private void BeginArcMidAdjust(int index, Point a, Point b, string hint)
        {
            _arcMids[index] = DefaultArcMid(a, b);
            _awaitingArcMid = true;
            _arcSegmentIndex = index;
            _draggingArcMid = false;
            EnsureArcMidHandle();
            MoveArcMidHandle(_arcMids[index]);
            RemovePreview();
            RemovePendingDot();
            RedrawGeometry(false);
            UpdateArcCentralAngle();
            _host.ShowNotification(hint);
        }

        private void EnsureArcMidHandle()
        {
            if (_arcMidHandle != null) return;
            EnsureTempLayer();
            // 中点手柄：高亮色填充 + 白描边，明显区别于普通顶点，提示可拖动
            _arcMidHandle = new Ellipse
            {
                Width = ArcMidHandleDiameter,
                Height = ArcMidHandleDiameter,
                Fill = new SolidColorBrush(Color.FromRgb(0x2E, 0x8B, 0x57)),
                Stroke = Brushes.White,
                StrokeThickness = 1.5,
                IsHitTestVisible = false
            };
            // 中点手柄必须盖过线型选项框，否则弧中点靠近选项框时会被挡住、抓不到
            Panel.SetZIndex(_arcMidHandle, 30000);
            _tempLayer.Children.Add(_arcMidHandle);
        }

        private void MoveArcMidHandle(Point p)
        {
            EnsureArcMidHandle();
            WpfCanvas.SetLeft(_arcMidHandle, p.X - ArcMidHandleDiameter / 2);
            WpfCanvas.SetTop(_arcMidHandle, p.Y - ArcMidHandleDiameter / 2);
        }

        private void RemoveArcMidHandle()
        {
            if (_arcMidHandle != null && _tempLayer != null && _tempLayer.Children.Contains(_arcMidHandle))
                _tempLayer.Children.Remove(_arcMidHandle);
            _arcMidHandle = null;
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
            int previewIndex = _points.Count - 1;
            _previewPath.Stroke = InkBrush();
            _previewPath.StrokeThickness = StrokeThickness();
            // 虚线开关与线型独立：预览段取"下一段"的虚线状态
            _previewPath.StrokeDashArray = _dashedSegments.Contains(previewIndex)
                ? new DoubleCollection(new[] { 5.0, 3.0 })
                : null;
            _previewPath.Data = kind == SegmentKind.Arc
                ? BuildArcGeometry(from, DefaultArcMid(from, cursor), cursor)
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

        /// <summary>
        /// 显示/移动线型选项框。首次调用时创建，之后只重新定位——
        /// 位置始终贴着「最后一个已固定的点」，随取点过程逐步前移。
        /// </summary>
        private void ShowKindPopup(Point anchor)
        {
            try
            {
                EnsureTempLayer();

                if (_kindPopup == null)
                {
                    _kindButtons.Clear();
                    _kindRects.Clear();

                    var stack = new StackPanel { Orientation = Orientation.Horizontal };
                    // 线型只有两种：直线 / 圆弧。虚线是独立开关，不再是第三种线型。
                    foreach (SegmentKind kind in new[] { SegmentKind.Line, SegmentKind.Arc })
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

                    // 分隔线 + 虚线开关
                    stack.Children.Add(new Border
                    {
                        Width = 1,
                        Height = 14,
                        Margin = new Thickness(4, 0, 4, 0),
                        Background = new SolidColorBrush(Color.FromRgb(0xDD, 0xDD, 0xDD))
                    });

                    _dashToggleButton = new Border
                    {
                        Background = Brushes.Transparent,
                        Padding = new Thickness(5, 2, 5, 2),
                        Child = new TextBlock
                        {
                            Text = "虚线",
                            FontSize = 12,
                            Foreground = Brushes.Black
                        }
                    };
                    stack.Children.Add(_dashToggleButton);

                    // 分隔线 + 定长开关
                    stack.Children.Add(new Border
                    {
                        Width = 1,
                        Height = 14,
                        Margin = new Thickness(4, 0, 4, 0),
                        Background = new SolidColorBrush(Color.FromRgb(0xDD, 0xDD, 0xDD))
                    });

                    _fixedToggleButton = new Border
                    {
                        Background = Brushes.Transparent,
                        Padding = new Thickness(5, 2, 5, 2),
                        Child = new TextBlock
                        {
                            Text = "定长",
                            FontSize = 12,
                            Foreground = Brushes.Black
                        }
                    };
                    stack.Children.Add(_fixedToggleButton);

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
                }

                _popupAnchor = anchor;
                PositionKindPopup(_lastCursor);
                UpdateKindHighlight();
            }
            catch { }
        }

        /// <summary>
        /// 摆放线型选项框。只在生成 / 锚点变化时定位一次，之后固定不动：
        /// 绝不做"跟随鼠标实时避让"——那会让框一直躲开光标，鼠标永远追不上、点不到按钮。
        /// 位置取「锚点相对鼠标的反侧」，让框落在锚点外侧，避开光标与后续落点。
        /// </summary>
        private void PositionKindPopup(Point cursor)
        {
            if (_kindPopup == null) return;
            try
            {
                _kindPopup.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double width = _kindPopup.DesiredSize.Width;
                double height = _kindPopup.DesiredSize.Height;
                double gap = 16 * _dpiScale;

                Point anchor = _popupAnchor;
                double canvasWidth = _canvas.ActualWidth;
                double canvasHeight = _canvas.ActualHeight;

                // 鼠标相对锚点的方向 → 框放到反侧（优先水平，其次垂直）
                double dx = cursor.X - anchor.X;
                double dy = cursor.Y - anchor.Y;
                double left, top;
                if (Math.Abs(dx) >= Math.Abs(dy))
                {
                    left = dx >= 0 ? anchor.X - width - gap : anchor.X + gap;
                    top = anchor.Y - height / 2;
                }
                else
                {
                    left = anchor.X - width / 2;
                    top = dy >= 0 ? anchor.Y - height - gap : anchor.Y + gap;
                }

                // 反侧放不下（贴边）→ 换到鼠标同一侧，仍与锚点留出 gap
                if (left < 0 || left + width > canvasWidth)
                {
                    double alt = dx >= 0 ? anchor.X + gap : anchor.X - width - gap;
                    if (alt >= 0 && alt + width <= canvasWidth) left = alt;
                }
                if (top < 0 || top + height > canvasHeight)
                {
                    double alt = dy >= 0 ? anchor.Y + gap : anchor.Y - height - gap;
                    if (alt >= 0 && alt + height <= canvasHeight) top = alt;
                }

                // 边界约束
                if (left < 0) left = 0;
                if (left + width > canvasWidth) left = Math.Max(0, canvasWidth - width);
                if (top < 0) top = 0;
                if (top + height > canvasHeight) top = Math.Max(0, canvasHeight - height);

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

                if (_dashToggleButton != null)
                {
                    x += 9; // 分隔线：1px 宽 + 左右各 4px 边距
                    _dashToggleButton.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    _dashToggleRect = new Rect(x, y,
                        _dashToggleButton.DesiredSize.Width, _dashToggleButton.DesiredSize.Height);
                    x += _dashToggleButton.DesiredSize.Width;
                }

                if (_fixedToggleButton != null)
                {
                    x += 9; // 分隔线：1px 宽 + 左右各 4px 边距
                    _fixedToggleButton.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    _fixedToggleRect = new Rect(x, y,
                        _fixedToggleButton.DesiredSize.Width, _fixedToggleButton.DesiredSize.Height);
                }
            }
            catch { }
        }

        private bool IsInsideKindPopup(Point p)
        {
            return GetKindAtPoint(p).HasValue || _dashToggleRect.Contains(p) || _fixedToggleRect.Contains(p);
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

            if (_dashToggleButton != null)
            {
                _dashToggleButton.Background = _currentDashed
                    ? new SolidColorBrush(Color.FromRgb(216, 234, 255))
                    : Brushes.Transparent;
            }

            if (_fixedToggleButton != null)
            {
                _fixedToggleButton.Background = _fixedSideLength
                    ? new SolidColorBrush(Color.FromRgb(216, 234, 255))
                    : Brushes.Transparent;
            }
        }

        /// <summary>切换下一段的虚线开关；已生效的段不受影响，改的是从下一段起的线型。</summary>
        private void ToggleDashed()
        {
            if (_finished) return;
            _currentDashed = !_currentDashed;
            // 应用到当前"从最后一点出发的下一段"，与 SelectKind 的语义一致
            if (_points.Count > 0 && _points.Count - 1 < _kinds.Count)
            {
                int index = _points.Count - 1;
                if (_currentDashed) _dashedSegments.Add(index);
                else _dashedSegments.Remove(index);
                RedrawGeometry(false);
            }
            UpdateKindHighlight();
            _host.ShowNotification(_currentDashed ? "下一段：虚线" : "下一段：实线");
        }

        private void ToggleFixedSideLength()
        {
            if (_finished) return;
            _fixedSideLength = !_fixedSideLength;
            UpdateKindHighlight();

            if (!_fixedSideLength)
            {
                _host.ShowNotification("定长已关闭，恢复自由长度");
                return;
            }

            double side = _points.Count >= 2 ? Distance(_points[0], _points[1]) : 0;
            _host.ShowNotification(side > 0
                ? "定长已开启：每段按首段长度 " + ((int)Math.Round(side)) + " 绘制"
                : "定长已开启：先画第一段确定边长");
        }

        /// <summary>
        /// 定长模式下把待定点约束到「距上一点等于首段长度」的位置；
        /// 靠近起点时直接吸附回起点，让闭合落点一目了然。
        /// </summary>
        private Point ConstrainPoint(Point cursor)
        {
            if (_awaitingArcMid) return cursor;
            if (_points.Count < 2) return cursor;
            // 靠近起点一律吸附：让"回起点闭合"有明确视觉反馈（与定长模式无关）
            if (Distance(cursor, _points[0]) <= CloseSnapRadius) return _points[0];
            if (!_fixedSideLength) return cursor;

            double side = Distance(_points[0], _points[1]);
            if (side <= 0.001) return cursor;

            Point last = _points[_points.Count - 1];
            Vector direction = cursor - last;
            if (direction.Length < 0.001) return cursor;
            direction.Normalize();
            return last + direction * side;
        }

        /// <summary>
        /// 定长模式闭合时，若最后一笔因累积误差回不到起点（长度与首段不符），
        /// 以首段为基准把已画点重排成正 n 边形（n = 已固定点数），保证首尾精确闭合。
        /// </summary>
        private bool RebuildAsRegularPolygon()
        {
            int n = _points.Count;
            if (n < 3) return false;

            // 圆弧段依赖各自的中点，重排顶点会让弧失真，有弧时不修正
            foreach (SegmentKind kind in _kinds)
            {
                if (kind == SegmentKind.Arc) return false;
            }

            double side = Distance(_points[0], _points[1]);
            if (side <= 0.001) return false;

            // 以首段方向为基准，按已画点的转向依次旋转外角 2π/n
            double turn = 2.0 * Math.PI / n;
            Vector first = _points[1] - _points[0];
            Vector second = _points[2] - _points[1];
            double cross = first.X * second.Y - first.Y * second.X;
            double direction = cross >= 0 ? 1.0 : -1.0;

            var rebuilt = new List<Point>(n)
            {
                _points[0],
                _points[1]
            };
            for (int i = 2; i < n; i++)
            {
                Point previous = rebuilt[i - 2];
                Point current = rebuilt[i - 1];
                Vector step = current - previous;
                step.Normalize();
                double angle = Math.Atan2(step.Y, step.X) + direction * turn;
                rebuilt.Add(new Point(
                    current.X + Math.Cos(angle) * side,
                    current.Y + Math.Sin(angle) * side));
            }

            _points.Clear();
            _points.AddRange(rebuilt);

            foreach (int index in new List<int>(_arcMids.Keys))
            {
                if (index + 1 < _points.Count)
                    _arcMids[index] = DefaultArcMid(_points[index], _points[index + 1]);
            }

            ClearFixedDots();
            foreach (Point vertex in _points) AddFixedDot(vertex);
            return true;
        }

        private void ClearFixedDots()
        {
            if (_tempLayer != null)
            {
                foreach (UIElement dot in _fixedDots) _tempLayer.Children.Remove(dot);
            }
            _fixedDots.Clear();
        }

        // ===== 夹角 / 圆心角提示 =====

        /// <summary>
        /// 已固定线段与「最后一点→光标」之间的夹角。
        /// 圆弧段在选定中点之前同样按直线（弦）计算，便于先看折线夹角。
        /// </summary>
        private void UpdateStraightAngle(Point cursor)
        {
            if (_points.Count < 2)
            {
                HideAngleBadge();
                return;
            }

            Point vertex = _points[_points.Count - 1];
            Point previous = _points[_points.Count - 2];
            Vector back = previous - vertex;
            Vector forward = cursor - vertex;
            if (back.Length < 1.0 || forward.Length < 1.0)
            {
                HideAngleBadge();
                return;
            }

            back.Normalize();
            forward.Normalize();
            double dot = Math.Max(-1.0, Math.Min(1.0, back.X * forward.X + back.Y * forward.Y));
            double degrees = Math.Acos(dot) * 180.0 / Math.PI;

            // 标签放在角平分线外侧，避开顶点与选项框
            Vector bisector = back + forward;
            if (bisector.Length < 0.001) bisector = new Vector(-back.Y, back.X);
            bisector.Normalize();

            ShowAngleBadge(((int)Math.Round(degrees)).ToString() + "°", vertex + bisector * 40.0);
        }

        /// <summary>拖动圆弧中点时显示的圆心角（弧的实际跨度，优弧大于 180°）。</summary>
        private void UpdateArcCentralAngle()
        {
            if (_arcSegmentIndex < 0 || _arcSegmentIndex >= _points.Count)
            {
                HideAngleBadge();
                return;
            }

            Point start = _points[_arcSegmentIndex];
            Point end = _arcSegmentIndex + 1 < _points.Count ? _points[_arcSegmentIndex + 1] : _points[0];
            Point mid;
            if (!_arcMids.TryGetValue(_arcSegmentIndex, out mid))
            {
                HideAngleBadge();
                return;
            }

            Point center;
            double radius;
            bool clockwise;
            double sweep;
            if (!TryComputeArc(start, mid, end, out center, out radius, out clockwise, out sweep))
            {
                HideAngleBadge();
                return;
            }

            double degrees = sweep * 180.0 / Math.PI;
            if (degrees < 0.5 || degrees > 359.5)
            {
                HideAngleBadge();
                return;
            }

            // 标签显示在圆心位置（需求：圆弧的弧度显示在圆心）
            ShowAngleBadge(((int)Math.Round(degrees)).ToString() + "°", center);
        }

        private void ShowAngleBadge(string text, Point anchor)
        {
            try
            {
                EnsureTempLayer();
                if (_angleBadge == null)
                {
                    _angleText = new TextBlock
                    {
                        FontSize = 12,
                        Foreground = Brushes.Black
                    };
                    _angleBadge = new Border
                    {
                        Background = Brushes.White,
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(5, 1, 5, 1),
                        CornerRadius = new CornerRadius(2),
                        Child = _angleText,
                        IsHitTestVisible = false
                    };
                    Panel.SetZIndex(_angleBadge, 9700);
                    _tempLayer.Children.Add(_angleBadge);
                }

                _angleText.Text = text;
                _angleBadge.Visibility = Visibility.Visible;
                _angleBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

                double width = _angleBadge.DesiredSize.Width;
                double height = _angleBadge.DesiredSize.Height;
                double left = anchor.X - width / 2.0;
                double top = anchor.Y - height / 2.0;
                double canvasWidth = _canvas.ActualWidth;
                double canvasHeight = _canvas.ActualHeight;

                if (left < 0) left = 0;
                if (left + width > canvasWidth) left = Math.Max(0, canvasWidth - width);
                if (top < 0) top = 0;
                if (top + height > canvasHeight) top = Math.Max(0, canvasHeight - height);

                WpfCanvas.SetLeft(_angleBadge, left);
                WpfCanvas.SetTop(_angleBadge, top);
            }
            catch { }
        }

        private void HideAngleBadge()
        {
            if (_angleBadge != null) _angleBadge.Visibility = Visibility.Collapsed;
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
                    if (!_arcMids.TryGetValue(i, out mid)) mid = DefaultArcMid(from, to);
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
                    StrokeDashArray = _dashedSegments.Contains(i)
                        ? new DoubleCollection(new[] { 5.0, 3.0 })
                        : null,
                    IsHitTestVisible = false
                };
                _geometryLayer.Children.Add(path);
            }
        }

        /// <summary>
        /// 把当前已固定的几何转换为真正的墨迹集合（每条边一段 Stroke）。
        /// 线段用两点 Stroke，圆弧按采样点生成；虚线由 DrawingAttributes.DashStyle 表达。
        /// closed=true 时补上"最后一点→起点"的闭合段。
        /// </summary>
        private StrokeCollection BuildStrokes(bool closed)
        {
            var result = new StrokeCollection();
            if (_points.Count < 2) return result;

            int segmentCount = closed ? _points.Count : _points.Count - 1;
            if (segmentCount <= 0) return result;

            Color color = InkColor();
            double thickness = StrokeThickness();

            for (int i = 0; i < segmentCount; i++)
            {
                Point from = _points[i];
                Point to = (closed && i == _points.Count - 1) ? _points[0] : _points[i + 1];
                SegmentKind kind = i < _kinds.Count ? _kinds[i] : SegmentKind.Line;
                bool dashed = _dashedSegments.Contains(i);

                if (kind == SegmentKind.Arc)
                {
                    Point mid;
                    if (!_arcMids.TryGetValue(i, out mid)) mid = DefaultArcMid(from, to);
                    if (dashed)
                    {
                        var arcPts = GeometryStrokeBuilder.ArcPoints(from, mid, to);
                        if (arcPts != null && arcPts.Count >= 2)
                        {
                            foreach (var s in GeometryStrokeBuilder.DashedFromPoints(arcPts, color, thickness))
                                result.Add(s);
                            continue;
                        }
                    }
                    result.Add(GeometryStrokeBuilder.Arc(from, mid, to, color, thickness));
                }
                else
                {
                    if (dashed)
                    {
                        var linePts = new List<Point> { from, to };
                        foreach (var s in GeometryStrokeBuilder.DashedFromPoints(linePts, color, thickness))
                            result.Add(s);
                        continue;
                    }
                    result.Add(GeometryStrokeBuilder.Line(from, to, color, thickness));
                }
            }
            return result;
        }

        /// <summary>
        /// 把几何墨迹写入画布。宿主若有 ReplaceStrokes 能力则走它（并入撤销历史），
        /// 否则直接追加到 Strokes——两条路径都保证结果是可被橡皮/套索操作的真正墨迹。
        /// </summary>
        private void CommitStrokes(StrokeCollection strokes)
        {
            if (strokes == null || strokes.Count == 0) return;
            try
            {
                if (_host.ReplaceStrokes(null, strokes)) return;
            }
            catch { }
            try
            {
                _canvas.Strokes.Add(strokes);
            }
            catch (Exception ex)
            {
                _host.Log("多边形：写入墨迹失败 " + ex.Message, PluginLogLevel.Error);
            }
        }

        /// <summary>
        /// 圆弧的默认中点：取两端中点后沿中垂线偏移一小段，确保三点不共线、
        /// 在未手动拉动中点前也能画出可见的弧（而不是退化成直线）。
        /// 偏移量随弦长自适应，约为弦长的 12%。
        /// </summary>
        private static Point DefaultArcMid(Point a, Point b)
        {
            Point mid = Midpoint(a, b);
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.001) return mid;
            // 中垂线单位向量：(-dy, dx)/len
            double bulge = len * 0.12;
            return new Point(mid.X - dy / len * bulge, mid.Y + dx / len * bulge);
        }

        /// <summary>过三点（起点、中点、终点）的圆弧；三点共线时退化为直线。</summary>
        private static Geometry BuildArcGeometry(Point a, Point mid, Point b)
        {
            Point center;
            double radius;
            bool clockwise;
            double sweep;
            if (!TryComputeArc(a, mid, b, out center, out radius, out clockwise, out sweep))
                return new LineGeometry(a, b);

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

        /// <summary>
        /// 由弧上三点求圆心、半径、方向与实际跨度（弧度）。
        /// 三点共线或半径过大时返回 false（调用方退化为直线）。
        /// </summary>
        private static bool TryComputeArc(Point a, Point mid, Point b,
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
            _arcMidHandle = null;
            _draggingArcMid = false;
            _closeOnUp = false;
            _previewPath = null;
            _fixedDots.Clear();
            _kindPopup = null;
            _kindButtons.Clear();
            _kindRects.Clear();
            _angleBadge = null;
            _angleText = null;
            _dashToggleButton = null;
            _dashToggleRect = Rect.Empty;
            _fixedToggleButton = null;
            _fixedToggleRect = Rect.Empty;

            try { HideGrid(); } catch { }

            // 提交笔迹前先解除宿主的墨迹抑制：宿主在抑制期会把"新增笔迹"当残留剥掉
            // （StrokesChanged 兜底钩子 + StrokeCollected 最后一道闸门），
            // 图形必须在解除抑制之后写入，否则"完成即整体消失"。
            // 同一 UI 线程同步执行，解除到提交之间不会插入任何输入事件。
            try { _host.SetInkPreviewSuppressed(false); } catch { }

            // 正式几何：保留则转成真正的墨迹（Stroke）写入画布，橡皮/套索/撤销才能操作它；
            // 否则整体移除。注意：不能把 _geometryLayer 直接留在画布上——
            // 那是 Canvas 子元素（且 IsHitTestVisible=false），宿主的橡皮擦（EraseByPoint/
            // EraseByStroke）与套索选择（Select）只作用于 inkCanvas.Strokes，
            // 会完全无法操作插件画出的图形。
            try
            {
                if (_geometryLayer != null)
                {
                    bool hasContent = _geometryLayer.Children.Count > 0;
                    if (keepGeometry && hasContent)
                    {
                        var strokes = BuildStrokes(closed: true);
                        if (strokes.Count > 0)
                            _host.CommitElementInsertHistory(_geometryLayer); // 兼容旧宿主：保留元素历史能力
                        CommitStrokes(strokes);
                    }
                    else if (_canvas.Children.Contains(_geometryLayer))
                    {
                        _canvas.Children.Remove(_geometryLayer);
                    }
                }
            }
            catch { }
            // 几何层只是临时预览载体，无论是否保留都必须从画布移除
            try
            {
                if (_geometryLayer != null && _canvas.Children.Contains(_geometryLayer))
                    _canvas.Children.Remove(_geometryLayer);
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
