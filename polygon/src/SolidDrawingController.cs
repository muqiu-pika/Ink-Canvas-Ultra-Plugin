using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
// 宿主存在同名类型 Ink_Canvas.Canvas（命名空间成员优先于 using 别名，别名须换名）
using WpfCanvas = System.Windows.Controls.Canvas;

namespace Ink_Canvas.Plugins.Polygon
{
    /// <summary>立体图形会话阶段。</summary>
    internal enum SolidPhase
    {
        DrawBase,          // 取点画底面（带虚线开关）
        PickMode,          // 选择 柱体 / 锥体 / 自定义
        PrismPlaceTop,     // 柱体：拖动放置与底面同形的顶面
        PyramidPickApex,   // 锥体：点击选择顶点
        CustomDraw         // 自定义：逐条自由画棱线（不闭合、端点吸附顶点），点「确定」完成
    }

    /// <summary>立体图形的三种构造方式。</summary>
    internal enum SolidMode
    {
        Prism,
        Pyramid,
        Custom
    }

    /// <summary>
    /// 立体图形绘制控制器（v2）。
    ///
    /// 与旧版最大的区别：不再依赖"墨迹识别 + 猜测边形 + 自动透视投影"，改为**全手工、所见即所得**：
    ///   ① 底面：逐点取点（与多边形工具一致），每段可用虚线开关标实/虚；
    ///   ② 类型：柱体 / 锥体 / 自定义；
    ///   ③ 柱体：自动复制一个与底面**形状大小完全相同**、全部实线的顶面，用户拖动放置、松开固定；
    ///      顶面各点与底面各点用直线相连，连线的实/虚由底面相邻边的实/虚决定；
    ///   ④ 锥体：用户点选一个顶点，顶点与底面每个点相连，连线实/虚规则同上；
    ///   ⑤ 自定义：进入 底面/顶面/高 子菜单，分别绘制；顶面全实线；高可画多条、带实/虚开关，
    ///      并且起止点自动吸附到底面/顶面的顶点。
    ///
    /// 最终线稿是一个整体（可撤销），底面轮廓保留。
    /// </summary>
    internal sealed class SolidDrawingController
    {
        private enum InputSource { None, Mouse, Stylus, Touch }
        /// <summary>当前正在为哪个部件取点。</summary>
        private enum WorkTarget { None, Base, Top, Height }
        /// <summary>段线型：直线或圆弧（虚线是独立开关，与线型无关）。</summary>
        private enum SegmentKind { Line, Arc }

        private const double PointDiameter = 9.0;
        private const double PendingPointDiameter = 11.0;
        private const double GridStep = 40.0;
        private const double CloseSnapRadius = 24.0;
        // 顶点吸附半径：触摸落点比鼠标粗糙得多，16px 太严导致"吸不太上"。
        // 放大到 32px（再按 DPI 缩放），并配合吸附高亮给出明确视觉反馈。
        private const double VertexSnapRadius = 32.0;
        private const double ArcMidHandleDiameter = 13.0;
        private const double ArcMidGrabRadius = 22.0;
        private const double SuppressMilliseconds = 100.0;
        private const double MoveThrottleMilliseconds = 8.0;

        private readonly IPluginHost _host;
        private InkCanvas _canvas;
        private InkCanvasEditingMode _previousEditingMode;
        private bool _finished;
        private double _dpiScale = 1.0;

        // 会话状态
        private SolidPhase _phase = SolidPhase.DrawBase;
        private SolidMode _mode;
        private bool _baseReady;

        // 底面：顶点 + 每条边(pts[i]→pts[i+1])的线型/虚线/弧中点
        private readonly List<Point> _basePts = new List<Point>();
        private readonly List<bool> _baseDash = new List<bool>();
        private readonly List<SegmentKind> _baseKinds = new List<SegmentKind>();
        private readonly Dictionary<int, Point> _baseArcMids = new Dictionary<int, Point>();

        // 顶面（柱体拖动生成 / 自定义取点）；顶面永远全实线
        private readonly List<Point> _topPts = new List<Point>();
        private readonly List<SegmentKind> _topKinds = new List<SegmentKind>();
        private readonly Dictionary<int, Point> _topArcMids = new Dictionary<int, Point>();
        private Vector _topOffset;

        // 锥体顶点
        private Point _apex;
        private bool _apexReady;

        // 自定义：多条高，每条是一组点 + 每段线型/虚线/弧中点
        private readonly List<List<Point>> _heights = new List<List<Point>>();
        private readonly List<List<bool>> _heightDashes = new List<List<bool>>();
        private readonly List<List<SegmentKind>> _heightKinds = new List<List<SegmentKind>>();
        private readonly List<Dictionary<int, Point>> _heightArcMids = new List<Dictionary<int, Point>>();

        // ===== 通用取点工作区（底面/顶面/高共用） =====
        private WorkTarget _workTarget = WorkTarget.None;
        private readonly List<Point> _workPts = new List<Point>();
        private readonly List<bool> _workDash = new List<bool>();
        private readonly List<SegmentKind> _workKinds = new List<SegmentKind>();
        /// <summary>圆弧段索引 → 弧上中点（未取时用两端中点）。</summary>
        private readonly Dictionary<int, Point> _workArcMids = new Dictionary<int, Point>();
        private readonly List<UIElement> _workDots = new List<UIElement>();
        private Ellipse _workPending;
        private Path _workRubber;
        private bool _currentDash;             // 下一段是否虚线
        private SegmentKind _currentKind = SegmentKind.Line; // 下一段线型
        private bool _workAllowDash = true;    // 顶面绘制时为 false
        private bool _awaitingArcMid;          // 正在为刚完成的圆弧段取中点
        private int _arcSegmentIndex = -1;
        private bool _draggingArcMid;          // 正抓住圆弧中点手柄拖动
        private Ellipse _arcMidHandle;         // 圆弧中点手柄（固定在弧上，可拖动）
        /// <summary>闭合段是圆弧、已建好该段并调好中点，等待用户再次点起点真正闭合。</summary>
        private bool _closingArcPending;
        /// <summary>最后一笔选圆弧后直接按下起点：在 Up 阶段进入圆弧闭合流程。</summary>
        private bool _arcCloseTapPending;
        /// <summary>闭合段圆弧中点已调好、按下起点：在 Up 阶段直接闭合（不得再进中点调整）。</summary>
        private bool _finishOnUp;

        // 输入去重
        private InputSource _source = InputSource.None;
        private TouchDevice _activeTouchDevice;
        private DateTime _suppressUntil = DateTime.MinValue;
        private bool _releasingCaptures;
        private DateTime _lastMoveUtc = DateTime.MinValue;
        private Point _lastCursor;

        // 图层
        private WpfCanvas _gridOverlay;
        private WpfCanvas _tempLayer;
        private WpfCanvas _geometryLayer;

        // 选择菜单（主类型菜单 / 自定义子菜单 通用）
        private Border _menu;
        private readonly List<KeyValuePair<Rect, string>> _menuRects =
            new List<KeyValuePair<Rect, string>>();
        private Point _menuAnchor;

        // 取点选项框（直线 / 圆弧 / 虚线开关 / [完成本条]）
        private Border _pointPopup;
        private readonly List<KeyValuePair<Rect, SegmentKind>> _kindRects =
            new List<KeyValuePair<Rect, SegmentKind>>();
        private readonly List<KeyValuePair<SegmentKind, Border>> _kindButtons =
            new List<KeyValuePair<SegmentKind, Border>>();
        private Border _dashToggleVisual;
        private Rect _dashToggleRect = Rect.Empty;
        private Rect _actionRect = Rect.Empty;
        /// <summary>选项框锚点（最后一个已固定点）：点击选项后按它重建，避免选项框跳位。</summary>
        private Point _pointAnchor;
        /// <summary>夹角 / 圆心角提示徽标（只读显示，不参与命中）。</summary>
        private Border _angleBadge;
        private TextBlock _angleText;
        /// <summary>按下是否落在选项框内（与多边形工具一致：Down 标记、Up 处理）。</summary>
        private bool _pressedInsidePointPopup;
        /// <summary>本次按下已被 UI（菜单/选项框）消费：保证同一手势的 Up 绝不落点。</summary>
        private bool _uiConsumedThisPress;
        /// <summary>柱体/锥体：是否正处于"按住拖动放置"过程中（拖动时才显示顶面/顶点）。</summary>
        private bool _draggingPlace;

        /// <summary>绘制会话结束时触发一次。</summary>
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

            try { _dpiScale = Math.Max(1.0, VisualTreeHelper.GetDpi(_canvas).DpiScaleX); }
            catch { _dpiScale = 1.0; }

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
            _host.BoardModeChanged += OnBoardModeChanged;

            EnsureTempLayer();
            ShowGrid();
            BeginWork(WorkTarget.Base, allowDash: true, phase: SolidPhase.DrawBase);
            _host.ShowNotification("立体图形：逐点画出底面（回起点闭合，可切虚线）；Esc 取消");
        }

        public void Cancel()
        {
            Finish(false, null);
        }

        private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e)
        {
            ShowGrid();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Finish(false, "立体图形：已取消");
        }

        private void OnWindowDeactivated(object sender, EventArgs e)
        {
            if (!_finished) Finish(false, null);
        }

        private void OnCaptureLost(object sender, EventArgs e)
        {
            if (_releasingCaptures || _finished || _source == InputSource.None) return;
        }

        private void OnBoardModeChanged(object sender, BoardModeChangedEventArgs e)
        {
            if (_finished) return;
            bool has = _geometryLayer != null && _geometryLayer.Children.Count > 0;
            Finish(has, has ? "立体图形：已保存已画出的部分" : null);
        }

        // ===== 输入入口 =====

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            Point p = e.GetPosition(_canvas);
            if (HasMenu() && MenuTap(p)) { e.Handled = true; _uiConsumedThisPress = true; return; }

            // 闭合意图（点起点）必须绕过抬笔后的抑制窗口：
            // 画完最后一段圆弧松手会设置 ~100ms 抑制，紧接着点起点闭合若落在此窗口内，
            // 第一次点击会被吞掉（HandleDown 根本不被调用），表现为"第一次闭合无效、第二次才闭合"。
            bool closeIntent = !HasMenu() && IsCollecting() && _workPts.Count >= 3
                && (Distance(p, _workPts[0]) <= CloseSnapRadius);

            if (_source != InputSource.None) { if (DateTime.Now < _suppressUntil) e.Handled = true; return; }
            if (DateTime.Now < _suppressUntil && !closeIntent) { e.Handled = true; return; }
            HandleDown(InputSource.Mouse, p, null, e);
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
            Point p = e.GetPosition(_canvas);
            if (HasMenu() && MenuTap(p)) { e.Handled = true; _uiConsumedThisPress = true; return; }
            // 落笔收笔后会有 Stylus 提升出的重复事件；闭合点击不受抑制窗口影响
            if (_source != InputSource.None) return;
            HandleDown(InputSource.Stylus, p, null, e);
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
            Point p = e.GetTouchPoint(_canvas).Position;
            if (HasMenu() && MenuTap(p)) { e.Handled = true; _uiConsumedThisPress = true; return; }
            if (_source != InputSource.None) return;
            HandleDown(InputSource.Touch, p, e.TouchDevice, e);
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

        // ===== 输入分发 =====

        private void HandleDown(InputSource source, Point point, TouchDevice device, RoutedEventArgs e)
        {
            e.Handled = true;

            // 类型选择菜单显示期间：画布上的点击不进入取点（只有菜单按钮生效），
            // 避免"闭合后点菜单旁边的空白处"意外开始画新的底面。
            if (HasMenu()) return;

            // ===== 闭合优先（排在选项框命中之上的最高优先级）=====
            // 只要有 >=3 个顶点、且按在起点附近，就一定要闭合。分三种情况：
            //   ① 正在调整某段圆弧的中点 → 用当前中点定稿，然后闭合；
            //   ② 闭合弧中点已调好 / 闭合段应为圆弧 → 直接闭合（圆弧取当前或默认中点）；
            //   ③ 直线闭合 → 直接闭合。
            // 关键：这里不再有"正在调中点就跳过"的死角——那会导致点起点毫无反应。
            // 小图形上起点常落在弧中点手柄的抓取半径内：闭合必须赢过"抓手柄"，
            // 否则点起点会被误当成拖中点（表现为"第一次闭合无效、第二次才闭合"）。
            Point closeProbe = SnapForWork(point);
            bool nearStart = Distance(closeProbe, _workPts.Count > 0 ? _workPts[0] : point) <= CloseSnapRadius
                || (_workPts.Count > 0 && Distance(point, _workPts[0]) <= CloseSnapRadius);
            // 只有底面绘制才走"回起点闭合"判定；自定义是一笔一笔画棱线，永不闭合。
            if (_phase == SolidPhase.DrawBase && IsCollecting() && _workPts.Count >= 3 && nearStart)
            {
                // 正在调整圆弧中点：把当前中点定稿（用户已拖到位），随后直接闭合
                if (_awaitingArcMid)
                {
                    if (_arcSegmentIndex >= 0)
                        _workArcMids[_arcSegmentIndex] = _workArcMids.ContainsKey(_arcSegmentIndex)
                            ? _workArcMids[_arcSegmentIndex] : DefaultArcMid(_workPts[_arcSegmentIndex], point);
                    _awaitingArcMid = false;
                    _arcSegmentIndex = -1;
                    _draggingArcMid = false;
                    RemoveArcMidHandle();
                }

                int closingSeg = _workPts.Count - 1;
                bool segMarkedArc = closingSeg >= 0 && closingSeg < _workKinds.Count
                    && _workKinds[closingSeg] == SegmentKind.Arc;
                bool shouldBeArc = _closingArcPending || _currentKind == SegmentKind.Arc || segMarkedArc;

                if (shouldBeArc)
                {
                    // 确保闭合段是圆弧且有中点（没有就用默认中点，画出可见的弧）
                    if (closingSeg >= 0 && closingSeg < _workKinds.Count)
                        _workKinds[closingSeg] = SegmentKind.Arc;
                    if (!_workArcMids.ContainsKey(closingSeg))
                        _workArcMids[closingSeg] = DefaultArcMid(_workPts[closingSeg], _workPts[0]);
                }

                ClearPointPopup();
                _source = source;
                _activeTouchDevice = device;
                _arcCloseTapPending = false;
                _finishOnUp = true;
                return;
            }

            // 取点阶段：按下落在选项框内只做标记（与多边形工具一致），实际处理在 Up 阶段。
            // 这样 Down 不消费输入、不重建选项框，避免选项框位置漂移导致点不中。
            if (IsCollecting() && IsInsidePointPopup(point))
            {
                _pressedInsidePointPopup = true;
                return;
            }

            _source = source;
            _activeTouchDevice = device;

            // 柱体/锥体放置阶段：按下不立即显示，标记"开始拖动"；移动时才显示预览
            if (_phase == SolidPhase.PrismPlaceTop || _phase == SolidPhase.PyramidPickApex)
            {
                _draggingPlace = true;
                // 捕获输入，保证拖出画布再松手也能收到 Up
                try
                {
                    switch (source)
                    {
                        case InputSource.Mouse: _canvas.CaptureMouse(); break;
                        case InputSource.Stylus: _canvas.CaptureStylus(); break;
                        case InputSource.Touch: if (device != null) _canvas.CaptureTouch(device); break;
                    }
                }
                catch { }
                return;
            }

            if (IsCollecting())
            {
                if (_awaitingArcMid)
                {
                    // 点击起点附近一律优先判为"闭合"，不能被"抓住中点手柄"抢先——
                    // 小图形时起点离弧中点很近，否则点起点会被误当成拖中点，导致闭合要点两次。
                    bool clickingStartToClose = _workPts.Count >= 3
                        && Distance(point, _workPts[0]) <= CloseSnapRadius;
                    Point mid = _workArcMids.ContainsKey(_arcSegmentIndex)
                        ? _workArcMids[_arcSegmentIndex] : point;
                    if (!clickingStartToClose && Distance(point, mid) <= ArcMidGrabRadius)
                    {
                        _draggingArcMid = true;
                        MoveArcMidHandle(mid);
                    }
                    EnsurePendingDot();
                    UpdatePendingDot(mid);
                }
                else
                {
                    EnsurePendingDot();
                    UpdatePendingDot(SnapForWork(point));
                }
            }
        }

        private void HandleMove(InputSource source, Point point, TouchDevice device, RoutedEventArgs e)
        {
            _lastCursor = point;
            e.Handled = true;

            // 浮动 UI（取点选项框 / 类型菜单）只在生成时定位一次，之后固定不动：
            // 绝不做 hover 实时避让，否则框会一直躲开鼠标，用户根本点不到按钮。

            // 选项框内按下：这是"点按钮"的移动，不当作落点/拖动
            if (_pressedInsidePointPopup) return;

            // 柱体/锥体：只有真正按住拖动时才显示顶面/顶点预览
            if (_draggingPlace)
            {
                if ((DateTime.Now - _lastMoveUtc).TotalMilliseconds < MoveThrottleMilliseconds) return;
                _lastMoveUtc = DateTime.Now;
                if (_phase == SolidPhase.PrismPlaceTop)
                {
                    Point c = Centroid(_basePts);
                    _topOffset = point - c;
                    // 拖动时实时生成并渲染顶面（与底面同形同大小），让用户看到放置位置
                    BuildTopFromBase();
                    RenderAll();
                }
                else if (_phase == SolidPhase.PyramidPickApex)
                {
                    _apex = point;
                    _apexReady = true;
                    RenderAll();
                }
                return;
            }

            if (IsCollecting())
            {
                // 抓住圆弧中点手柄后拖动：实时更新中点、手柄与弧。
                // 必须只处理发起拖动的那一路输入：触摸会提升出 MouseMove，
                // 两条事件流用不同坐标交错更新会造成“墨迹预览 + 实时弧”同时出现。
                if (_draggingArcMid)
                {
                    if (_source != source) return;
                    if ((DateTime.Now - _lastMoveUtc).TotalMilliseconds < MoveThrottleMilliseconds) return;
                    _lastMoveUtc = DateTime.Now;
                    Point snapped = SnapForWork(point);
                    _workArcMids[_arcSegmentIndex] = snapped;
                    MoveArcMidHandle(snapped);
                    UpdatePendingDot(snapped);
                    // 中点调整期间不能残留“最后一点→光标”的预览线：
                    // 它和弧的弦几乎重合，看起来就是“弧 + 一条直线”同时存在。
                    RemoveRubber();
                    RenderAll();
                    // 拖动圆弧中点：在圆心显示圆心角（弧度）
                    UpdateArcCentralAngleForWork();
                    return;
                }

                Point pt = SnapForWork(point);
                bool pressed = _source != InputSource.None;

                // hover 与按住都显示落点圆点
                UpdatePendingDot(pt);
                // 吸附高亮：让"已吸附到哪个顶点"一目了然，避免吸不准/以为没吸上
                UpdateSnapHighlight(pt);
                // 中点阶段不保留任何预览直线（否则会和弧的弦重合，看起来像“弧 + 直线”）
                if (_awaitingArcMid) { RemoveRubber(); return; }
                if (!pressed) return;
                if (_source != source) return;
                if ((DateTime.Now - _lastMoveUtc).TotalMilliseconds < MoveThrottleMilliseconds) return;
                _lastMoveUtc = DateTime.Now;
                UpdateRubber(pt);
                // 画直线时显示两段之间的夹角（自定义绘制不显示）
                if (_currentKind == SegmentKind.Line) UpdateStraightAngleForWork(pt);
                else HideAngleBadge();
            }
        }

        private void HandleUp(InputSource source, Point point, TouchDevice device, RoutedEventArgs e)
        {
            e.Handled = true;

            // 本次按下已被 UI（菜单/选项框）消费：绝不落点，直接收尾。
            if (_uiConsumedThisPress)
            {
                _uiConsumedThisPress = false;
                _pressedInsidePointPopup = false;
                _source = InputSource.None;
                return;
            }

            // ① 选项框点击：Down 标记、Up 处理（与多边形工具完全一致）
            if (_pressedInsidePointPopup)
            {
                _pressedInsidePointPopup = false;
                if (IsInsidePointPopup(point)) ApplyPointPopupChoice(point);
                return;
            }

            // 闭合段圆弧中点已调好、按下起点 → 直接闭合（显示柱体/锥体/自定义菜单）
            if (_finishOnUp)
            {
                _finishOnUp = false;
                InputSource cf = _source;
                _source = InputSource.None;
                _activeTouchDevice = null;
                ReleaseAllCaptures();
                if (cf == InputSource.None) return;
                _suppressUntil = DateTime.Now.AddMilliseconds(SuppressMilliseconds);
                _awaitingArcMid = false;
                _closingArcPending = false;
                _arcSegmentIndex = -1;
                RemoveArcMidHandle();
                RemovePendingDot();
                FinishWorkFace();
                return;
            }

            // 圆弧闭合点击（在 Down 阶段已识别，绕开选项框）：进入圆弧闭合流程
            if (_arcCloseTapPending)
            {
                _arcCloseTapPending = false;
                InputSource c = _source;
                _source = InputSource.None;
                _activeTouchDevice = null;
                ReleaseAllCaptures();
                if (c == InputSource.None) return;
                _suppressUntil = DateTime.Now.AddMilliseconds(SuppressMilliseconds);
                BeginClosingArcAtStart();
                return;
            }

            InputSource current = _source;
            _source = InputSource.None;
            _activeTouchDevice = null;
            ReleaseAllCaptures();
            if (current == InputSource.None && !_draggingPlace) return;
            _suppressUntil = DateTime.Now.AddMilliseconds(SuppressMilliseconds);

            if (_draggingPlace)
            {
                _draggingPlace = false;
                if (_phase == SolidPhase.PrismPlaceTop)
                {
                    Point c = Centroid(_basePts);
                    _topOffset = point - c;
                    BuildTopFromBase();
                    ClearMenu();
                    CommitSolid();
                }
                else if (_phase == SolidPhase.PyramidPickApex)
                {
                    _apex = point;
                    _apexReady = true;
                    ClearMenu();
                    CommitSolid();
                }
                return;
            }

            // 抓住圆弧中点拖动后松手：固定中点，不落新点
            if (_draggingArcMid)
            {
                _draggingArcMid = false;
                Point snapped = SnapForWork(point);
                int finishedSeg = _arcSegmentIndex;
                _workArcMids[finishedSeg] = snapped;
                _awaitingArcMid = false;
                _arcSegmentIndex = -1;
                RemoveArcMidHandle();
                RemovePendingDot();

                // 自定义：圆弧中点定稿即完成本笔，再清空工作区开始下一笔
                if (_phase == SolidPhase.CustomDraw)
                {
                    CompleteCustomStroke();
                    return;
                }
                // 闭合段的圆弧，中点调好、松手即闭合，直接进入类型选择。覆盖两种进入方式：
                //  ① 点起点进入的闭合弧（_closingArcPending）：_arcSegmentIndex = Count-1；
                //  ② 最后一笔圆弧的落点就在起点附近——三角形底面常见：画 A、B 后第三点落回 A，
                //     落点前 Count=2 不足 3，CommitWorkPoint 不会走闭合分支，该弧被记为段 Count-2。
                //     此时若仍只判 finishedSeg == Count-1 就永远为 false，
                //     松手不闭合、必须再点一次起点，表现为"第一次闭合无效、第二次才闭合"。
                //     补上「段终点靠近起点」的几何判定，让这类最后一笔圆弧松手即闭合。
                bool isClosingSegment = _workPts.Count >= 3 && finishedSeg >= 0 && (
                    finishedSeg == _workPts.Count - 1
                    || (finishedSeg == _workPts.Count - 2
                        && Distance(_workPts[finishedSeg + 1], _workPts[0]) <= CloseSnapRadius));
                if (_closingArcPending || isClosingSegment)
                {
                    ClearPointPopup();
                    _closingArcPending = false;
                    RemoveRubber();
                    // 确保闭合段确实是圆弧且有中点
                    if (finishedSeg >= 0 && finishedSeg < _workKinds.Count)
                        _workKinds[finishedSeg] = SegmentKind.Arc;
                    if (!_workArcMids.ContainsKey(finishedSeg))
                        _workArcMids[finishedSeg] = DefaultArcMid(_workPts[finishedSeg], _workPts[0]);
                    FinishWorkFace();
                    return;
                }
                RenderAll();
                {
                    Point anchor = _workPts.Count > 0 ? _workPts[_workPts.Count - 1] : snapped;
                    ShowPointPopupForWork(anchor);
                    _host.ShowNotification("圆弧中点已固定，继续取点");
                }
                return;
            }

            // 中点阶段但没抓住手柄：
            // 点击落在起点附近 → 直接用当前中点闭合（兜底；正常已由 Down 阶段的闭合优先捕获）
            if (_awaitingArcMid)
            {
                if (_workPts.Count >= 3
                    && Distance(point, _workPts[0]) <= CloseSnapRadius)
                {
                    _awaitingArcMid = false;
                    _closingArcPending = false;
                    _arcSegmentIndex = -1;
                    RemoveArcMidHandle();
                    RemovePendingDot();
                    FinishWorkFace();
                }
                return;
            }

            if (IsCollecting())
            {
                CommitWorkPoint(SnapForWork(point));
            }
        }

        // ===== 通用取点 =====

        private bool IsCollecting()
        {
            return _phase == SolidPhase.DrawBase || _phase == SolidPhase.CustomDraw;
        }

        private void BeginWork(WorkTarget target, bool allowDash, SolidPhase phase)
        {
            ClearMenu();
            ClearPointPopup();
            ClearWorkDots();
            RemoveRubber();
            RemovePendingDot();
            RemoveArcMidHandle();
            _draggingArcMid = false;
            _workTarget = target;
            _workAllowDash = allowDash;
            _currentDash = false;
            _currentKind = SegmentKind.Line;
            _awaitingArcMid = false;
            _arcSegmentIndex = -1;
            _closingArcPending = false;
            _arcCloseTapPending = false;
            _finishOnUp = false;
            _phase = phase;
            _workPts.Clear();
            _workDash.Clear();
            _workKinds.Clear();
            _workArcMids.Clear();
            ShowGrid();
            RenderAll();
        }

        /// <summary>
        /// 自定义绘制时所有可作为端点的顶点：
        /// ① 底面顶点、顶面顶点；
        /// ② 锥体顶点（若自定义阶段存在）；
        /// ③ 已画好的每条棱线的两个端点 —— 这是"新线段端点吸附到上一笔端点"的关键，
        ///    例如画锥体侧棱：第一笔定的尖点不在底面/顶面顶点里，之前吸不上，
        ///    后续侧棱的终点应能吸附到它，多条棱线才能在尖点汇聚。
        /// </summary>
        private IEnumerable<Point> CollectCustomSnapVertices()
        {
            foreach (Point v in _basePts) yield return v;
            foreach (Point v in _topPts) yield return v;
            if (_apexReady) yield return _apex;
            foreach (var line in _heights)
            {
                if (line == null || line.Count == 0) continue;
                yield return line[0];
                if (line.Count > 1) yield return line[line.Count - 1];
            }
        }

        /// <summary>
        /// 取点吸附：
        /// ① 底面绘制（DrawBase）——靠近首个顶点就吸上去，让"回起点闭合"有明确视觉反馈；
        /// ② 自定义绘制（CustomDraw）——端点吸附到所有已知顶点：底面/顶面、
        ///    以及已画出的棱线端点（见 <see cref="CollectCustomSnapVertices"/>）。
        /// </summary>
        private Point SnapForWork(Point p)
        {
            // 自定义：端点吸附到所有已知顶点（底面/顶面 + 已画棱线端点）。
            // 触摸落点天生比鼠标粗糙，吸附半径按 DPI 放大，并对"离得最近的那个顶点"
            // 无条件取胜——半径内一律吸走，避免判定过严导致"吸不太上"。
            if (_phase == SolidPhase.CustomDraw)
            {
                double best = VertexSnapRadius * Math.Max(1.0, _dpiScale);
                Point result = p;
                foreach (Point v in CollectCustomSnapVertices())
                {
                    double d = Distance(v, p);
                    if (d < best) { best = d; result = v; }
                }
                return result;
            }

            // 底面绘制：靠近起点吸附，便于闭合
            if (_workPts.Count >= 2)
            {
                if (Distance(p, _workPts[0]) <= CloseSnapRadius) return _workPts[0];
                return p;
            }

            return p;
        }

        /// <summary>
        /// 最后一笔是圆弧、点起点闭合：把"最后顶点→起点"这段设为圆弧，
        /// 用默认中点画出最终弧并显示中点手柄，等待用户拖动调整。
        /// </summary>
        private void BeginClosingArcAtStart()
        {
            if (_workPts.Count < 3) return;
            Point first = _workPts[0];
            int segIndex = _workPts.Count - 1;
            if (segIndex >= 0 && segIndex < _workKinds.Count)
            {
                _workKinds[segIndex] = SegmentKind.Arc;
                _workDash[segIndex] = _currentDash;
            }
            _closingArcPending = true;
            BeginArcMidAdjust(segIndex, _workPts[segIndex], first,
                "圆弧：拖动弧上的中点手柄调整弧度，松手即闭合");
        }

        private void CommitWorkPoint(Point point)
        {
            if (_finished) return;

            // ① 圆弧段等待中点：正常由 HandleUp 的手柄拖动处理；这里兜底
            if (_awaitingArcMid)
            {
                _workArcMids[_arcSegmentIndex] = point;
                _awaitingArcMid = false;
                _arcSegmentIndex = -1;
                _draggingArcMid = false;
                RemoveArcMidHandle();
                RemovePendingDot();
                if (_closingArcPending)
                {
                    ClearPointPopup();
                    _host.ShowNotification("圆弧中点已固定，再点一次起点即可闭合");
                }
                else
                {
                    Point anchor = _workPts.Count > 0 ? _workPts[_workPts.Count - 1] : point;
                    ShowPointPopupForWork(anchor);
                    _host.ShowNotification("圆弧中点已固定，继续取点");
                }
                RenderAll();
                return;
            }

            // 自定义：一笔一笔画。每笔只有两个端点（圆弧再调中点），
            // 第二点落下即完成本笔并立即开始下一笔；各笔互相独立、首尾不相连、不闭合。
            // 点「确定」才把整体图形提交完成。
            if (_phase == SolidPhase.CustomDraw)
            {
                if (_workPts.Count == 0)
                {
                    // 本笔起点
                    _workPts.Add(point);
                    _workKinds.Add(_currentKind);
                    _workDash.Add(_currentDash);
                    AddWorkDot(point);
                    ShowPointPopupForWork(point);
                    RenderAll();
                    return;
                }

                // 本笔终点：与起点重合则不落点
                if (Distance(point, _workPts[_workPts.Count - 1]) < 1.0) return;

                _workPts.Add(point);
                int seg = _workPts.Count - 2;
                if (seg < _workKinds.Count)
                {
                    _workKinds[seg] = _currentKind;
                    _workDash[seg] = _currentDash;
                }
                else
                {
                    _workKinds.Add(_currentKind);
                    _workDash.Add(_currentDash);
                }
                AddWorkDot(point);
                RenderAll();

                // 圆弧：先调中点，中点定稿后才算完成本笔
                if (_currentKind == SegmentKind.Arc && !_workArcMids.ContainsKey(seg))
                {
                    BeginArcMidAdjust(seg, _workPts[seg], _workPts[seg + 1],
                        "圆弧：拖动弧上的中点手柄调整弧度，松手即完成本笔，可继续画下一笔");
                    return;
                }

                // 直线：两点落定即完成本笔
                CompleteCustomStroke();
                return;
            }

            // 面：回到起点即闭合（无"闭合"按钮，纯靠吸附）。仅底面阶段，自定义不闭合。
            if (_phase == SolidPhase.DrawBase && _workPts.Count >= 3
                && Distance(point, _workPts[0]) <= CloseSnapRadius)
            {
                // 闭合段是圆弧且尚未调整中点：进入圆弧闭合流程
                if (_currentKind == SegmentKind.Arc && !_closingArcPending)
                {
                    BeginClosingArcAtStart();
                    return;
                }

                // 闭合段圆弧已调好中点，或本来就是直线段：正常闭合
                FinishWorkFace();
                return;
            }

            if (_workPts.Count > 0 && Distance(point, _workPts[_workPts.Count - 1]) < 1.0) return;

            // 线型作用于"刚完成的段"：用户先选线型、再落终点，两点之间立刻按该线型绘制。
            // kinds[i] 表示 pts[i]→pts[i+1] 这段的线型。落新点形成段 seg=(新点索引-1)，
            // 把当前线型写到该段；这样"选圆弧→落第二点"马上形成弧并出现中点手柄。
            _workPts.Add(point);
            int newIdx = _workPts.Count - 1;
            if (newIdx == 0)
            {
                _workKinds.Add(_currentKind);   // 第一个点：占位
                _workDash.Add(_currentDash);
            }
            else
            {
                int seg = newIdx - 1;
                while (_workKinds.Count <= seg)
                {
                    _workKinds.Add(SegmentKind.Line);
                    _workDash.Add(false);
                }
                _workKinds[seg] = _currentKind;
                _workDash[seg] = _currentDash;
                // 为闭合段预留一格，保证 kinds.Count >= pts.Count
                while (_workKinds.Count < _workPts.Count)
                {
                    _workKinds.Add(_currentKind);
                    _workDash.Add(_currentDash);
                }
            }
            AddWorkDot(point);
            ShowPointPopupForWork(point);
            RenderAll();

            if (_workPts.Count == 1)
            {
                _host.ShowNotification("立体图形：选择线型/虚线，然后继续取点；回起点自动闭合");
                return;
            }

            // 新完成的段是圆弧 → 立即以默认中点画出最终弧，显示中点手柄等待拖动
            int completed = _workPts.Count - 2;
            if (_workKinds[completed] == SegmentKind.Arc && !_workArcMids.ContainsKey(completed))
            {
                BeginArcMidAdjust(completed, _workPts[completed], _workPts[completed + 1],
                    "圆弧：拖动弧上的中点手柄调整弧度，松手固定；若这是最后一段，点击起点即可闭合");
            }
        }

        private void FinishWorkFace()
        {
            _closingArcPending = false;
            if (_workTarget == WorkTarget.Base)
            {
                _basePts.Clear();
                _baseDash.Clear();
                _baseKinds.Clear();
                _baseArcMids.Clear();
                _basePts.AddRange(_workPts);
                _baseDash.AddRange(_workDash);
                _baseKinds.AddRange(_workKinds);
                foreach (var kv in _workArcMids) _baseArcMids[kv.Key] = kv.Value;
                _baseReady = true;
                ClearWorkDots();
                RemoveRubber();
                RemovePendingDot();
                RemoveArcMidHandle();
                ClearPointPopup();
                // 底面已确定：清空取点工作区，后续只由 _basePts 渲染，
                // 避免工作区分支把同一条轮廓再画一遍、也避免点击被取点逻辑截走。
                _workPts.Clear();
                _workDash.Clear();
                _workKinds.Clear();
                _workArcMids.Clear();
                _awaitingArcMid = false;
                _arcSegmentIndex = -1;
                RenderAll();
                ShowMainMenu();
            }
        }

        /// <summary>
        /// 自定义绘制：把当前这一笔（两个端点，圆弧另有中点）收进棱线集合，
        /// 清空工作区以便开始下一笔。各笔独立，互不相连。
        /// </summary>
        private void CompleteCustomStroke()
        {
            if (_workPts.Count >= 2)
            {
                _heights.Add(new List<Point>(_workPts));
                _heightDashes.Add(new List<bool>(_workDash));
                _heightKinds.Add(new List<SegmentKind>(_workKinds));
                var mids = new Dictionary<int, Point>();
                foreach (var kv in _workArcMids) mids[kv.Key] = kv.Value;
                _heightArcMids.Add(mids);
            }

            ClearWorkDots();
            RemoveRubber();
            RemovePendingDot();
            RemoveArcMidHandle();
            _awaitingArcMid = false;
            _arcSegmentIndex = -1;
            _draggingArcMid = false;
            _workPts.Clear();
            _workDash.Clear();
            _workKinds.Clear();
            _workArcMids.Clear();
            HideAngleBadge();
            RenderAll();

            // 本笔已完成，选项框跟随光标重新出现，方便直接调线型继续下一笔
            ShowPointPopupForWork(_lastCursor);
        }

        /// <summary>
        /// 自定义绘制点「确定」：把当前正在画的那一条（若已有两点）并入棱线集合，
        /// 然后整体提交为最终图形并结束会话。
        /// </summary>
        private void ConfirmCustomDrawing()
        {
            // 正在画的那一条也要保留，避免点「确定」时丢掉最后一段
            if (_workPts.Count >= 2)
            {
                _heights.Add(new List<Point>(_workPts));
                _heightDashes.Add(new List<bool>(_workDash));
                _heightKinds.Add(new List<SegmentKind>(_workKinds));
                var mids = new Dictionary<int, Point>();
                foreach (var kv in _workArcMids) mids[kv.Key] = kv.Value;
                _heightArcMids.Add(mids);
            }

            ClearWorkDots();
            RemoveRubber();
            RemovePendingDot();
            RemoveArcMidHandle();
            ClearPointPopup();
            _workPts.Clear();
            _workDash.Clear();
            _workKinds.Clear();
            _workArcMids.Clear();
            RenderAll();
            CommitSolid();
        }

        private void AddWorkDot(Point p)
        {
            EnsureTempLayer();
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
            _workDots.Add(dot);
        }

        private void ClearWorkDots()
        {
            if (_tempLayer != null)
            {
                foreach (var d in _workDots)
                    if (_tempLayer.Children.Contains(d)) _tempLayer.Children.Remove(d);
            }
            _workDots.Clear();
        }

        private void EnsurePendingDot()
        {
            if (_workPending != null) return;
            EnsureTempLayer();
            _workPending = new Ellipse
            {
                Width = PendingPointDiameter,
                Height = PendingPointDiameter,
                Fill = Brushes.White,
                Stroke = Brushes.Black,
                StrokeThickness = 1.5,
                IsHitTestVisible = false
            };
            _tempLayer.Children.Add(_workPending);
        }

        private void UpdatePendingDot(Point p)
        {
            EnsurePendingDot();
            WpfCanvas.SetLeft(_workPending, p.X - PendingPointDiameter / 2);
            WpfCanvas.SetTop(_workPending, p.Y - PendingPointDiameter / 2);
        }

        private void RemovePendingDot()
        {
            if (_workPending != null && _tempLayer != null && _tempLayer.Children.Contains(_workPending))
                _tempLayer.Children.Remove(_workPending);
            _workPending = null;
        }

        // ===== 圆弧中点手柄 =====

        /// <summary>进入圆弧中点调整：设默认中点、以最终样式画弧、显示中点手柄等待抓取。</summary>
        private void BeginArcMidAdjust(int index, Point a, Point b, string hint)
        {
            _workArcMids[index] = DefaultArcMid(a, b);
            _awaitingArcMid = true;
            _arcSegmentIndex = index;
            _draggingArcMid = false;
            EnsureArcMidHandle();
            MoveArcMidHandle(_workArcMids[index]);
            RemoveRubber();
            RemovePendingDot();
            RenderAll();
            // 弧形成后即在圆心显示圆心角（弧度）；自定义绘制不显示
            UpdateArcCentralAngleForWork();
            _host.ShowNotification(hint);
        }

        private void EnsureArcMidHandle()
        {
            if (_arcMidHandle != null) return;
            EnsureTempLayer();
            _arcMidHandle = new Ellipse
            {
                Width = ArcMidHandleDiameter,
                Height = ArcMidHandleDiameter,
                Fill = new SolidColorBrush(Color.FromRgb(0x2E, 0x8B, 0x57)),
                Stroke = Brushes.White,
                StrokeThickness = 1.5,
                IsHitTestVisible = false
            };
            // 中点手柄必须盖过选项框/预览层，否则弧中点靠近选项框时会被挡住、抓不到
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

        private void UpdateRubber(Point cursor)
        {
            if (_workPts.Count == 0) { RemoveRubber(); return; }
            EnsureTempLayer();
            if (_workRubber == null)
            {
                _workRubber = new Path { IsHitTestVisible = false, StrokeThickness = StrokeThickness(), StrokeLineJoin = PenLineJoin.Round };
                _tempLayer.Children.Add(_workRubber);
            }
            Point from = _workPts[_workPts.Count - 1];
            // 只有底面绘制才做"回起点闭合"吸附；自定义逐条画棱线，不闭合
            bool snap = _phase == SolidPhase.DrawBase && _workPts.Count >= 3
                && Distance(cursor, _workPts[0]) <= CloseSnapRadius;
            Point to = snap ? _workPts[0] : cursor;
            _workRubber.Stroke = InkBrush();
            _workRubber.StrokeThickness = StrokeThickness();
            _workRubber.StrokeDashArray = _currentDash ? DashArray() : null;
            _workRubber.Data = _currentKind == SegmentKind.Arc
                ? BuildArcGeometry(from, DefaultArcMid(from, to), to)
                : (Geometry)new LineGeometry(from, to);
        }

        /// <summary>吸附高亮环：需要在吸附到顶点时给出明确视觉反馈。</summary>
        private Ellipse _snapRing;
        /// <summary>当前已吸附到的顶点（无吸附时为"不存在"哨兵）。</summary>
        private Point _snapTarget = new Point(double.NaN, double.NaN);

        /// <summary>
        /// 吸附视觉反馈：当当前待定点确实落在某个底面/顶面顶点上时，
        /// 在该顶点画一个高亮圆环；否则隐藏。
        /// </summary>
        private void UpdateSnapHighlight(Point snapped)
        {
            try
            {
                if (_phase != SolidPhase.CustomDraw) { HideSnapHighlight(); return; }

                // snapped 与光标本身不同 → 说明发生了吸附。
                // 候选集必须与 SnapForWork 完全一致，否则吸到了棱线端点却没有高亮反馈。
                bool snappedToVertex = false;
                foreach (Point v in CollectCustomSnapVertices())
                    if (Distance(v, snapped) < 0.5) { snappedToVertex = true; break; }

                if (!snappedToVertex) { HideSnapHighlight(); return; }
                if (!double.IsNaN(_snapTarget.X) && Distance(_snapTarget, snapped) < 0.5) return;

                _snapTarget = snapped;
                EnsureTempLayer();
                if (_snapRing == null)
                {
                    _snapRing = new Ellipse
                    {
                        Width = 22,
                        Height = 22,
                        Fill = Brushes.Transparent,
                        Stroke = new SolidColorBrush(Color.FromRgb(0x1E, 0x88, 0xE5)),
                        StrokeThickness = 2.5,
                        IsHitTestVisible = false
                    };
                    Panel.SetZIndex(_snapRing, 30500);
                    _tempLayer.Children.Add(_snapRing);
                }
                _snapRing.Visibility = Visibility.Visible;
                WpfCanvas.SetLeft(_snapRing, snapped.X - 11);
                WpfCanvas.SetTop(_snapRing, snapped.Y - 11);
            }
            catch { }
        }

        private void HideSnapHighlight()
        {
            if (_snapRing != null) _snapRing.Visibility = Visibility.Collapsed;
            _snapTarget = new Point(double.NaN, double.NaN);
        }

        private void RemoveRubber()
        {
            if (_workRubber != null && _tempLayer != null && _tempLayer.Children.Contains(_workRubber))
                _tempLayer.Children.Remove(_workRubber);
            _workRubber = null;
        }

        // ===== 夹角 / 圆心角提示 =====

        /// <summary>
        /// 画直线时显示「已固定段与当前光标段」的夹角。
        /// 自定义绘制（CustomDraw）不显示角度。
        /// </summary>
        private void UpdateStraightAngleForWork(Point cursor)
        {
            if (_phase == SolidPhase.CustomDraw) { HideAngleBadge(); return; }
            if (_workPts.Count < 2 || _awaitingArcMid) { HideAngleBadge(); return; }

            Point vertex = _workPts[_workPts.Count - 1];
            Point previous = _workPts[_workPts.Count - 2];
            Vector back = previous - vertex;
            Vector forward = cursor - vertex;
            if (back.Length < 1.0 || forward.Length < 1.0) { HideAngleBadge(); return; }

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

        /// <summary>
        /// 画圆弧时在「圆心」显示该弧的圆心角（弧度）。
        /// 自定义绘制（CustomDraw）不显示。
        /// </summary>
        private void UpdateArcCentralAngleForWork()
        {
            if (_phase == SolidPhase.CustomDraw) { HideAngleBadge(); return; }
            if (_arcSegmentIndex < 0) { HideAngleBadge(); return; }

            Point start, end;
            if (_arcSegmentIndex < _workPts.Count - 1)
            {
                start = _workPts[_arcSegmentIndex];
                end = _workPts[_arcSegmentIndex + 1];
            }
            else if (_arcSegmentIndex == _workPts.Count - 1 && _workPts.Count > 0)
            {
                // 闭合段（最后一点→起点）
                start = _workPts[_arcSegmentIndex];
                end = _workPts[0];
            }
            else { HideAngleBadge(); return; }

            Point mid;
            if (!_workArcMids.TryGetValue(_arcSegmentIndex, out mid))
                mid = DefaultArcMid(start, end);

            Point center;
            double radius;
            bool clockwise;
            double sweep;
            if (!GeometryStrokeBuilder.TryComputeArc(start, mid, end,
                    out center, out radius, out clockwise, out sweep))
            { HideAngleBadge(); return; }

            double degrees = sweep * 180.0 / Math.PI;
            if (degrees < 0.5 || degrees > 359.5) { HideAngleBadge(); return; }

            // 按要求显示在圆心位置
            ShowAngleBadge(((int)Math.Round(degrees)).ToString() + "°", center);
        }

        private void ShowAngleBadge(string text, Point anchor)
        {
            try
            {
                EnsureTempLayer();
                if (_angleBadge == null)
                {
                    _angleText = new TextBlock { FontSize = 12, Foreground = Brushes.Black };
                    _angleBadge = new Border
                    {
                        Background = Brushes.White,
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(5, 1, 5, 1),
                        CornerRadius = new CornerRadius(2),
                        Child = _angleText,
                        IsHitTestVisible = false
                    };
                    Panel.SetZIndex(_angleBadge, 10500);
                    _tempLayer.Children.Add(_angleBadge);
                }

                _angleText.Text = text;
                _angleBadge.Visibility = Visibility.Visible;
                _angleBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

                double w = _angleBadge.DesiredSize.Width;
                double h = _angleBadge.DesiredSize.Height;
                double left = anchor.X - w / 2.0;
                double top = anchor.Y - h / 2.0;
                double cw = _canvas.ActualWidth, ch = _canvas.ActualHeight;

                if (left < 0) left = 0;
                if (left + w > cw) left = Math.Max(0, cw - w);
                if (top < 0) top = 0;
                if (top + h > ch) top = Math.Max(0, ch - h);

                WpfCanvas.SetLeft(_angleBadge, left);
                WpfCanvas.SetTop(_angleBadge, top);
            }
            catch { }
        }

        private void HideAngleBadge()
        {
            if (_angleBadge != null) _angleBadge.Visibility = Visibility.Collapsed;
        }

        // ===== 取点选项框（直线 / 圆弧 / 虚线开关 / [完成本条]） =====

        /// <summary>
        /// 显示取点选项框，样式与多边形工具一致：直线 / 圆弧 两选一 + 独立虚线开关。
        /// 面绘制不再有「闭合」按钮（回起点自动闭合）；只有「高」绘制保留「完成本条」。
        /// 顶面绘制（_workAllowDash=false）只显示直线/圆弧，无虚线开关、无动作按钮。
        /// </summary>
        private void ShowPointPopupForWork(Point anchor)
        {
            // 鼠标相对锚点的方向：选项框要显示在鼠标的对侧。
            // 点击选项按钮后重建时用 _pointAnchor 且鼠标位置不变，方向保持一致。
            Point mouse = _lastCursor;
            ShowPointPopupForWork(anchor, mouse);
        }

        private void ShowPointPopupForWork(Point anchor, Point mouse)
        {
            try
            {
                _pointAnchor = anchor;
                EnsureTempLayer();
                ClearPointPopup();

                var stack = new StackPanel { Orientation = Orientation.Horizontal };
                _kindRects.Clear();
                _kindButtons.Clear();
                _dashToggleVisual = null;

                // 线型：直线 / 圆弧（与多边形工具一致）
                foreach (SegmentKind kind in new[] { SegmentKind.Line, SegmentKind.Arc })
                {
                    var b = new Border
                    {
                        Padding = new Thickness(5, 2, 5, 2),
                        Background = kind == _currentKind ? HighlightBrush() : Brushes.Transparent,
                        Child = new TextBlock
                        {
                            Text = kind == SegmentKind.Line ? "直线" : "圆弧",
                            FontSize = 12,
                            Foreground = Brushes.Black
                        },
                        Tag = kind
                    };
                    _kindButtons.Add(new KeyValuePair<SegmentKind, Border>(kind, b));
                    stack.Children.Add(b);
                }

                // 虚线开关（仅允许虚线的部件显示：底面/高）
                if (_workAllowDash)
                {
                    stack.Children.Add(Separator());
                    var dash = new Border
                    {
                        Padding = new Thickness(5, 2, 5, 2),
                        Background = _currentDash ? HighlightBrush() : Brushes.Transparent,
                        Child = new TextBlock { Text = "虚线", FontSize = 12, Foreground = Brushes.Black }
                    };
                    _dashToggleVisual = dash;
                    stack.Children.Add(dash);
                }

                // 自定义绘制才有「确定」（点了整体提交完成）；面绘制不显示动作按钮（回起点自动闭合）
                _actionRect = Rect.Empty;
                if (_phase == SolidPhase.CustomDraw)
                {
                    stack.Children.Add(Separator());
                    stack.Children.Add(new Border
                    {
                        Padding = new Thickness(6, 2, 6, 2),
                        Background = Brushes.Transparent,
                        Child = new TextBlock { Text = "确定", FontSize = 12, Foreground = Brushes.Black }
                    });
                }

                _pointPopup = new Border
                {
                    Background = Brushes.White,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(4, 2, 4, 2),
                    CornerRadius = new CornerRadius(2),
                    Child = stack,
                    IsHitTestVisible = false
                };
                Panel.SetZIndex(_pointPopup, 10000);
                _tempLayer.Children.Add(_pointPopup);

                _pointPopup.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double w = _pointPopup.DesiredSize.Width, h = _pointPopup.DesiredSize.Height;
                double gap = 16 * _dpiScale;
                double left, top;
                ComputeFloatingPopupPosition(anchor, mouse, w, h, gap, out left, out top);
                WpfCanvas.SetLeft(_pointPopup, left);
                WpfCanvas.SetTop(_pointPopup, top);

                // 记录各按钮命中矩形
                double x = left + _pointPopup.Padding.Left;
                double y = top + _pointPopup.Padding.Top;
                foreach (UIElement child in stack.Children)
                {
                    if (!(child is FrameworkElement fe)) continue;
                    fe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    double cw = fe.DesiredSize.Width, ch = fe.DesiredSize.Height;

                    if (fe is Border kb && kb.Tag is SegmentKind k)
                    {
                        _kindRects.Add(new KeyValuePair<Rect, SegmentKind>(new Rect(x, y, cw, ch), k));
                    }
                    else if (fe is Border dashB && dashB.Child is TextBlock dt && dt.Text == "虚线")
                    {
                        _dashToggleRect = new Rect(x, y, cw, ch);
                    }
                    else if (fe is Border ab && ab.Child is TextBlock at && at.Text == "确定")
                    {
                        _actionRect = new Rect(x, y, cw, ch);
                    }
                    x += cw + fe.Margin.Left + fe.Margin.Right;
                }
            }
            catch { }
        }

        /// <summary>
        /// hover 时实时重定位取点选项框，并把按钮命中矩形整体平移，保证避让后仍点得中。
        /// </summary>
        /// <summary>
        /// 浮动框/菜单的摆放：只在生成时定位一次，之后固定不动。
        /// 位置取「锚点相对鼠标的反侧」，让框落在锚点外侧——既避开光标与后续落点，
        /// 又因为不再随 hover 移动，鼠标可以正常移上去点按钮。
        /// </summary>
        private void ComputeFloatingPopupPosition(Point anchor, Point mouse,
            double w, double h, double gap, out double left, out double top)
        {
            double canvasWidth = _canvas.ActualWidth;
            double canvasHeight = _canvas.ActualHeight;

            double dx = mouse.X - anchor.X;
            double dy = mouse.Y - anchor.Y;
            if (Math.Abs(dx) >= Math.Abs(dy))
            {
                left = dx >= 0 ? anchor.X - w - gap : anchor.X + gap;
                top = anchor.Y - h / 2;
            }
            else
            {
                left = anchor.X - w / 2;
                top = dy >= 0 ? anchor.Y - h - gap : anchor.Y + gap;
            }

            // 反侧贴边放不下 → 换到鼠标同一侧，仍与锚点保持 gap
            if (left < 0 || left + w > canvasWidth)
            {
                double alt = dx >= 0 ? anchor.X + gap : anchor.X - w - gap;
                if (alt >= 0 && alt + w <= canvasWidth) left = alt;
            }
            if (top < 0 || top + h > canvasHeight)
            {
                double alt = dy >= 0 ? anchor.Y + gap : anchor.Y - h - gap;
                if (alt >= 0 && alt + h <= canvasHeight) top = alt;
            }

            if (left < 0) left = 0;
            if (left + w > canvasWidth) left = Math.Max(0, canvasWidth - w);
            if (top < 0) top = 0;
            if (top + h > canvasHeight) top = Math.Max(0, canvasHeight - h);
        }

        /// <summary>
        /// 安全的命中判断。Rect.Empty 上调用 Inflate/Contains 会抛 InvalidOperationException
        /// 并导致 UI 线程崩溃——所有选项命中都必须走这里（未设置的按钮矩形为 Rect.Empty）。
        /// </summary>
        private static bool RectContainsInflated(Rect r, Point p, double inflate)
        {
            if (r.IsEmpty || r.Width <= 0 || r.Height <= 0) return false;
            Rect q = r;
            q.Inflate(inflate, inflate);
            return q.Contains(p);
        }

        /// <summary>点击是否落在选项框任一按钮上（含少量外扩，触摸更容错）。</summary>
        private bool IsInsidePointPopup(Point p)
        {
            if (_pointPopup == null) return false;
            foreach (var pair in _kindRects)
            {
                if (RectContainsInflated(pair.Key, p, 2)) return true;
            }
            if (RectContainsInflated(_dashToggleRect, p, 2)) return true;
            if (RectContainsInflated(_actionRect, p, 2)) return true;
            return false;
        }

        /// <summary>
        /// 执行选项框点击。关键：按 _pointAnchor（最后一个已固定点）重建选项框，
        /// 绝不用点击坐标重建——否则选项框会跳到按钮位置，下一次就点不中了。
        /// </summary>
        private void ApplyPointPopupChoice(Point p)
        {
            if (_pointPopup == null) return;
            bool consumed = false;

            foreach (var pair in _kindRects)
            {
                if (RectContainsInflated(pair.Key, p, 2))
                {
                    _currentKind = pair.Value;
                    _host.ShowNotification(_currentKind == SegmentKind.Line ? "下一段：直线" : "下一段：圆弧");
                    consumed = true;
                    break;
                }
            }

            if (!consumed && RectContainsInflated(_dashToggleRect, p, 2))
            {
                _currentDash = !_currentDash;
                _host.ShowNotification(_currentDash ? "下一段：虚线" : "下一段：实线");
                consumed = true;
            }

            if (!consumed && RectContainsInflated(_actionRect, p, 2))
            {
                ConfirmCustomDrawing();
                return;
            }

            if (consumed)
            {
                // 只刷新按钮高亮，绝不重建选项框：
                // 重建会按"鼠标反方向"重新定位，鼠标此时正停在按钮上，
                // 选项框会瞬间跳到对侧，用户下次点原位置就落空并穿透点一个顶点。
                RefreshPointPopupHighlight();
                UpdateRubber(_lastCursor);
            }
        }

        /// <summary>只更新选项框按钮高亮，不改变位置或命中矩形。</summary>
        private void RefreshPointPopupHighlight()
        {
            foreach (var kv in _kindButtons)
                kv.Value.Background = kv.Key == _currentKind ? HighlightBrush() : Brushes.Transparent;
            if (_dashToggleVisual != null)
                _dashToggleVisual.Background = _currentDash ? HighlightBrush() : Brushes.Transparent;
        }

        private void ClearPointPopup()
        {
            if (_pointPopup != null && _tempLayer != null && _tempLayer.Children.Contains(_pointPopup))
                _tempLayer.Children.Remove(_pointPopup);
            _pointPopup = null;
            _kindRects.Clear();
            _kindButtons.Clear();
            _dashToggleVisual = null;
            _dashToggleRect = Rect.Empty;
            _actionRect = Rect.Empty;
        }

        // ===== 选择菜单（主类型 / 自定义子菜单） =====

        private bool HasMenu() { return _menu != null; }

        private bool MenuTap(Point p)
        {
            foreach (var pair in _menuRects)
            {
                if (RectContainsInflated(pair.Key, p, 2))
                {
                    HandleMenuChoice(pair.Value);
                    return true;
                }
            }
            return false;
        }

        private void ShowMainMenu()
        {
            Point anchor = SafeCentroid(_basePts);
            ShowMenu(new[] { "柱体", "锥体", "自定义", "重画" }, anchor);
        }

        /// <summary>锚点兜底：必须是有限值，否则菜单会定位到画布外而"看不见"。</summary>
        private Point SafeCentroid(IList<Point> pts)
        {
            Point c = Centroid(pts);
            if (double.IsNaN(c.X) || double.IsNaN(c.Y) || double.IsInfinity(c.X) || double.IsInfinity(c.Y))
                return new Point(_canvas.ActualWidth / 2, _canvas.ActualHeight / 2);
            return c;
        }

        private void ShowMenu(string[] options, Point anchor)
        {
            ClearMenu();
            var stack = new StackPanel { Orientation = Orientation.Horizontal };
            for (int i = 0; i < options.Length; i++)
            {
                if (i > 0) stack.Children.Add(Separator());
                stack.Children.Add(new Border
                {
                    Padding = new Thickness(6, 3, 6, 3),
                    Background = Brushes.Transparent,
                    Child = new TextBlock { Text = options[i], FontSize = 12, Foreground = Brushes.Black }
                });
            }
            _menu = new Border
            {
                Background = Brushes.White,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 2, 4, 2),
                CornerRadius = new CornerRadius(2),
                Child = stack,
                IsHitTestVisible = false
            };
            Panel.SetZIndex(_menu, 20000);
            EnsureTempLayer();
            _tempLayer.Children.Add(_menu);

            _menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double w = _menu.DesiredSize.Width, h = _menu.DesiredSize.Height;
            double left, top;
            ComputeFloatingPopupPosition(anchor, _lastCursor, w, h, 16 * _dpiScale, out left, out top);
            if (double.IsNaN(left) || double.IsNaN(top)) { left = 40; top = 40; }
            WpfCanvas.SetLeft(_menu, left);
            WpfCanvas.SetTop(_menu, top);
            _host.Log("立体图形[菜单]: 已显示于 (" + (int)left + "," + (int)top + ") 尺寸 "
                + (int)w + "x" + (int)h + " 画布 " + (int)_canvas.ActualWidth + "x" + (int)_canvas.ActualHeight,
                PluginLogLevel.Event);

            _menuRects.Clear();
            double x = left + _menu.Padding.Left;
            double y = top + _menu.Padding.Top;
            foreach (UIElement child in stack.Children)
            {
                if (!(child is FrameworkElement fe)) continue;
                fe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                if (fe is Border b && b.Child is TextBlock tb)
                {
                    _menuRects.Add(new KeyValuePair<Rect, string>(
                        new Rect(x, y, fe.DesiredSize.Width, fe.DesiredSize.Height), tb.Text));
                }
                x += fe.DesiredSize.Width + fe.Margin.Left + fe.Margin.Right;
            }
            _menuAnchor = anchor;
        }

        private void ClearMenu()
        {
            if (_menu != null && _tempLayer != null && _tempLayer.Children.Contains(_menu))
                _tempLayer.Children.Remove(_menu);
            _menu = null;
            _menuRects.Clear();
        }

        private void HandleMenuChoice(string choice)
        {
            if (_finished) return;

            // 主类型菜单
            if (choice == "柱体")
            {
                ClearMenu();
                _mode = SolidMode.Prism;
                _phase = SolidPhase.PrismPlaceTop;
                _draggingPlace = false;
                _topPts.Clear();
                _topOffset = new Vector(0, -Math.Max(60, baseWidth() * 0.8));
                // 选中后不画顶面：等用户按住拖动时才显示，松手确定
                _suppressUntil = DateTime.MinValue;
                _host.ShowNotification("立体图形：按住并拖动放置顶面（与底面同形同大小），松手固定");
                RenderAll(); // 只重画底面（顶面尚未生成）
                return;
            }
            if (choice == "锥体")
            {
                ClearMenu();
                _mode = SolidMode.Pyramid;
                _phase = SolidPhase.PyramidPickApex;
                _draggingPlace = false;
                _apexReady = false;
                _suppressUntil = DateTime.MinValue;
                _host.ShowNotification("立体图形：按住并拖动选择锥体顶点，松手固定");
                RenderAll(); // 只重画底面
                return;
            }
            if (choice == "自定义")
            {
                if (!_baseReady) { _host.ShowNotification("立体图形：请先画底面"); return; }
                ClearMenu();
                _mode = SolidMode.Custom;
                _apexReady = false; // 不吸附到不显示的锥体残留顶点
                _topPts.Clear();
                _topKinds.Clear();
                _topArcMids.Clear();
                _heights.Clear();
                _heightDashes.Clear();
                _heightKinds.Clear();
                _heightArcMids.Clear();
                // 直接进入自由绘制：与多边形工具一致（直线/圆弧 + 虚线开关），
                // 一笔一笔画、首尾不相连，端点自动吸附到底面各顶点；点「确定」完成。
                BeginWork(WorkTarget.Height, allowDash: true, phase: SolidPhase.CustomDraw);
                _host.ShowNotification("立体图形：逐条画棱线（端点自动吸附顶点），点「确定」完成");
                return;
            }
            if (choice == "重画")
            {
                ResetEverything();
                return;
            }
        }

        private void ResetEverything()
        {
            ClearMenu();
            ClearPointPopup();
            ClearWorkDots();
            RemoveRubber();
            RemovePendingDot();
            RemoveArcMidHandle();
            _draggingArcMid = false;
            _closingArcPending = false;
            _arcCloseTapPending = false;
            _finishOnUp = false;
            _basePts.Clear(); _baseDash.Clear(); _baseKinds.Clear(); _baseArcMids.Clear();
            _topPts.Clear(); _topKinds.Clear(); _topArcMids.Clear();
            _heights.Clear(); _heightDashes.Clear(); _heightKinds.Clear(); _heightArcMids.Clear();
            _workPts.Clear(); _workDash.Clear(); _workKinds.Clear(); _workArcMids.Clear();
            _apexReady = false;
            _baseReady = false;
            _mode = SolidMode.Prism;
            BeginWork(WorkTarget.Base, allowDash: true, phase: SolidPhase.DrawBase);
            _host.ShowNotification("立体图形：重新画底面");
        }

        // ===== 柱体顶面 =====

        private void BuildTopFromBase()
        {
            _topPts.Clear();
            _topKinds.Clear();
            _topArcMids.Clear();
            foreach (Point p in _basePts) _topPts.Add(new Point(p.X + _topOffset.X, p.Y + _topOffset.Y));
            // 顶面与底面同形：线型与弧中点也一并平移复制（顶面仍全部实线，由 forceSolid 保证）
            _topKinds.AddRange(_baseKinds);
            foreach (var kv in _baseArcMids)
                _topArcMids[kv.Key] = new Point(kv.Value.X + _topOffset.X, kv.Value.Y + _topOffset.Y);
        }

        // ===== 渲染 =====

        private void RenderAll()
        {
            if (_geometryLayer == null) EnsureGeometryLayer();
            if (_geometryLayer == null) return;
            _geometryLayer.Children.Clear();

            Brush brush = InkBrush();
            double th = StrokeThickness();

            // 底面（按每段线型/虚线标记）
            if (_basePts.Count >= 2)
                DrawSegments(_geometryLayer, _basePts, _baseDash, _baseKinds, _baseArcMids,
                    closed: true, forceSolid: false, brush, th);

            // 顶面：柱体由拖动生成（复制底面的线型/弧），自定义由用户画；顶面一律全实线
            if (_topPts.Count >= 2)
                DrawSegments(_geometryLayer, _topPts, null, _topKinds, _topArcMids,
                    closed: true, forceSolid: true, brush, th);

            // 柱体：底面各点与顶面对应点相连
            if (_mode == SolidMode.Prism && _topPts.Count == _basePts.Count && _topPts.Count >= 3)
            {
                for (int i = 0; i < _basePts.Count; i++)
                {
                    bool dashed = ConnectorDashed(_baseDash, i);
                    AddLine(_geometryLayer, _basePts[i], _topPts[i], dashed, brush, th);
                }
            }

            // 锥体：顶点与底面各点相连
            if (_mode == SolidMode.Pyramid && _apexReady)
            {
                for (int i = 0; i < _basePts.Count; i++)
                {
                    bool dashed = ConnectorDashed(_baseDash, i);
                    AddLine(_geometryLayer, _apex, _basePts[i], dashed, brush, th);
                }
            }

            // 自定义：高（多条）
            for (int k = 0; k < _heights.Count; k++)
                DrawSegments(_geometryLayer, _heights[k], _heightDashes[k], _heightKinds[k], _heightArcMids[k],
                    closed: false, forceSolid: false, brush, th);

            // 正在取点的工作区。
            // 闭合段圆弧正在调中点时（_closingArcPending），必须按"闭合"渲染，
            // 否则最后一段（最后顶点→起点）不会被画出来，用户看不到正在调整的那条弧。
            // 自定义（CustomDraw）始终不闭合，按开放折线渲染。
            if (_workPts.Count >= 2)
            {
                bool closed = _phase != SolidPhase.CustomDraw
                    && (_closingArcPending || (_awaitingArcMid && _arcSegmentIndex == _workPts.Count - 1));
                DrawSegments(_geometryLayer, _workPts, _workDash, _workKinds, _workArcMids,
                    closed: closed, forceSolid: !_workAllowDash, brush, th);
            }
        }

        /// <summary>
        /// 连接线（侧棱 / 锥棱）的实/虚判定。
        ///
        /// 立体线稿的标准画法：只有「位于底面背面、被前面挡住」的顶点，
        /// 向上引出的竖线才画虚线；其余顶点（在可见轮廓上）的竖线一律实线。
        ///
        /// 背面顶点的几何特征：它两侧的底边**都是虚线**（两条连续虚边之间的那个落点）。
        /// 因此这里必须用「与」：edgeDash[i-1] && edgeDash[i]。
        /// 旧实现用「或」（任一条相邻边是虚线就画虚线），会把轮廓上只连一条虚边的顶点
        /// 也画成虚线，导致实线棱变成虚线，与立体图的明暗关系不符。
        /// </summary>
        private static bool ConnectorDashed(IList<bool> edgeDash, int i)
        {
            if (edgeDash == null || edgeDash.Count == 0) return false;
            int n = edgeDash.Count;
            // edgeDash[i] 表示顶点 i → i+1 这条底边；
            // 顶点 i 的两条相邻底边是 (i-1 → i) 与 (i → i+1)，两条都虚才判定为背面顶点。
            bool left = edgeDash[(i - 1 + n) % n];
            bool right = edgeDash[i % n];
            return left && right;
        }

        private void DrawSegments(WpfCanvas layer, IList<Point> pts, IList<bool> dash,
            IList<SegmentKind> kinds, IDictionary<int, Point> arcMids,
            bool closed, bool forceSolid, Brush brush, double thickness)
        {
            if (pts == null || pts.Count < 2) return;
            int segCount = closed ? pts.Count : pts.Count - 1;
            for (int i = 0; i < segCount; i++)
            {
                Point a = pts[i];
                Point b = closed && i == pts.Count - 1 ? pts[0] : pts[i + 1];
                // forceSolid 只强制"实线"（不画虚线），不影响线型：圆弧仍须按弧渲染。
                bool dashed = !forceSolid && dash != null && i < dash.Count && dash[i];
                bool isArc = kinds != null && i < kinds.Count && kinds[i] == SegmentKind.Arc;

                Geometry geometry;
                if (isArc)
                {
                    Point mid;
                    if (arcMids == null || !arcMids.TryGetValue(i, out mid)) mid = DefaultArcMid(a, b);
                    geometry = BuildArcGeometry(a, mid, b);
                }
                else
                {
                    geometry = new LineGeometry(a, b);
                }

                layer.Children.Add(new Path
                {
                    Data = geometry,
                    Stroke = brush,
                    StrokeThickness = thickness,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeDashArray = dashed ? new DoubleCollection(new[] { 5.0, 3.0 }) : null,
                    IsHitTestVisible = false
                });
            }
        }

        private static void AddLine(WpfCanvas layer, Point a, Point b, bool dashed, Brush brush, double thickness)
        {
            layer.Children.Add(new Path
            {
                Data = new LineGeometry(a, b),
                Stroke = brush,
                StrokeThickness = thickness,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeDashArray = dashed ? new DoubleCollection(new[] { 5.0, 3.0 }) : null,
                IsHitTestVisible = false
            });
        }

        private DoubleCollection DashArray() { return new DoubleCollection(new[] { 5.0, 3.0 }); }

        /// <summary>
        /// 把立体图形的全部几何（底面、顶面、侧棱/锥棱、自定义的高）转换成真正的墨迹。
        /// 与 RenderAll 的绘制规则一一对应，只是输出从 Path 元素换成 Stroke——
        /// 宿主的橡皮擦与套索选择只作用于 inkCanvas.Strokes，元素形式无法被操作。
        /// </summary>
        private StrokeCollection BuildAllStrokes()
        {
            var result = new StrokeCollection();
            Color color = InkColor();
            double th = StrokeThickness();

            if (_basePts.Count >= 2)
                AddSegmentStrokes(result, _basePts, _baseDash, _baseKinds, _baseArcMids,
                    closed: true, forceSolid: false, color, th);

            if (_topPts.Count >= 2)
                AddSegmentStrokes(result, _topPts, null, _topKinds, _topArcMids,
                    closed: true, forceSolid: true, color, th);

            if (_mode == SolidMode.Prism && _topPts.Count == _basePts.Count && _topPts.Count >= 3)
            {
                for (int i = 0; i < _basePts.Count; i++)
                {
                    bool dashed = ConnectorDashed(_baseDash, i);
                    AddConnectorStrokes(result, _basePts[i], _topPts[i], dashed, color, th);
                }
            }

            if (_mode == SolidMode.Pyramid && _apexReady)
            {
                for (int i = 0; i < _basePts.Count; i++)
                {
                    bool dashed = ConnectorDashed(_baseDash, i);
                    AddConnectorStrokes(result, _apex, _basePts[i], dashed, color, th);
                }
            }

            for (int k = 0; k < _heights.Count; k++)
                AddSegmentStrokes(result, _heights[k], _heightDashes[k], _heightKinds[k], _heightArcMids[k],
                    closed: false, forceSolid: false, color, th);

            return result;
        }

        /// <summary>侧棱/锥棱：实线一段 Stroke，虚线切成多段短 Stroke。</summary>
        private static void AddConnectorStrokes(StrokeCollection sink, Point a, Point b,
            bool dashed, Color color, double thickness)
        {
            if (dashed)
            {
                var linePts = new List<Point> { a, b };
                foreach (var s in GeometryStrokeBuilder.DashedFromPoints(linePts, color, thickness))
                    sink.Add(s);
                return;
            }
            sink.Add(GeometryStrokeBuilder.Line(a, b, color, thickness));
        }

        /// <summary>把一组顶点按线型/虚线规则追加为 Stroke（与 DrawSegments 同源规则）。</summary>
        private void AddSegmentStrokes(StrokeCollection sink, IList<Point> pts, IList<bool> dash,
            IList<SegmentKind> kinds, IDictionary<int, Point> arcMids,
            bool closed, bool forceSolid, Color color, double thickness)
        {
            if (pts == null || pts.Count < 2) return;
            int segCount = closed ? pts.Count : pts.Count - 1;
            for (int i = 0; i < segCount; i++)
            {
                Point a = pts[i];
                Point b = closed && i == pts.Count - 1 ? pts[0] : pts[i + 1];
                bool dashed = !forceSolid && dash != null && i < dash.Count && dash[i];
                bool isArc = kinds != null && i < kinds.Count && kinds[i] == SegmentKind.Arc;

                if (isArc)
                {
                    Point mid;
                    if (arcMids == null || !arcMids.TryGetValue(i, out mid)) mid = DefaultArcMid(a, b);
                    if (dashed)
                    {
                        var arcPts = GeometryStrokeBuilder.ArcPoints(a, mid, b);
                        if (arcPts != null && arcPts.Count >= 2)
                        {
                            foreach (var s in GeometryStrokeBuilder.DashedFromPoints(arcPts, color, thickness))
                                sink.Add(s);
                            continue;
                        }
                    }
                    sink.Add(GeometryStrokeBuilder.Arc(a, mid, b, color, thickness));
                }
                else
                {
                    if (dashed)
                    {
                        var linePts = new List<Point> { a, b };
                        foreach (var s in GeometryStrokeBuilder.DashedFromPoints(linePts, color, thickness))
                            sink.Add(s);
                        continue;
                    }
                    sink.Add(GeometryStrokeBuilder.Line(a, b, color, thickness));
                }
            }
        }

        /// <summary>写入画布：优先走宿主的 ReplaceStrokes（并入撤销历史），否则直接追加。</summary>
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
                _host.Log("立体图形：写入墨迹失败 " + ex.Message, PluginLogLevel.Error);
            }
        }


        private void CommitSolid()
        {
            RenderAll();
            bool has = _geometryLayer != null && _geometryLayer.Children.Count > 0;
            Finish(true, has ? "立体图形：已生成（可撤销）" : null);
        }

        // ===== 图层与样式 =====

        private void ShowGrid()
        {
            // 画布本身已有网格线（白板模式开启了方格/横线/四线格）时不再叠加临时网格，
            // 避免双重网格干扰取点。
            if (CanvasGridAvailable()) return;
            try
            {
                EnsureTempLayer();
                if (_gridOverlay != null && _tempLayer.Children.Contains(_gridOverlay)) return;
                _gridOverlay = new WpfCanvas { IsHitTestVisible = false };
                Panel.SetZIndex(_gridOverlay, 9200);
                _tempLayer.Children.Insert(0, _gridOverlay);

                Color bg = _host.CanvasBackgroundColor;
                bool light = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B >= 128;
                var brush = new SolidColorBrush(light
                    ? Color.FromArgb(40, 0, 0, 0)
                    : Color.FromArgb(50, 255, 255, 255));
                brush.Freeze();
                double w = _canvas.ActualWidth, h = _canvas.ActualHeight;
                for (double x = 0; x <= w; x += GridStep)
                    _gridOverlay.Children.Add(new Line { X1 = x, Y1 = 0, X2 = x, Y2 = h, Stroke = brush, StrokeThickness = 1, IsHitTestVisible = false });
                for (double y = 0; y <= h; y += GridStep)
                    _gridOverlay.Children.Add(new Line { X1 = 0, Y1 = y, X2 = w, Y2 = y, Stroke = brush, StrokeThickness = 1, IsHitTestVisible = false });
            }
            catch { }
        }

        private void HideGrid()
        {
            try { if (_gridOverlay != null && _tempLayer != null && _tempLayer.Children.Contains(_gridOverlay)) _tempLayer.Children.Remove(_gridOverlay); }
            catch { }
            _gridOverlay = null;
        }

        /// <summary>宿主画布当前是否已有网格线（宿主版本过低时按"没有"处理）。</summary>
        private bool CanvasGridAvailable()
        {
            try { return _host.IsCanvasGridVisible; }
            catch { return false; }
        }

        private void EnsureTempLayer()
        {
            if (_canvas == null) return;
            // 若临时层已存在但已脱离画布（被外部移除），必须重新挂回去，
            // 否则后续添加的菜单/手柄等全部不可见。
            if (_tempLayer != null)
            {
                if (!_canvas.Children.Contains(_tempLayer)) _canvas.Children.Add(_tempLayer);
                return;
            }
            _tempLayer = new WpfCanvas { IsHitTestVisible = false };
            Panel.SetZIndex(_tempLayer, 9800);
            _canvas.Children.Add(_tempLayer);
        }

        private void EnsureGeometryLayer()
        {
            if (_canvas == null) return;
            if (_geometryLayer != null)
            {
                if (!_canvas.Children.Contains(_geometryLayer)) _canvas.Children.Add(_geometryLayer);
                return;
            }
            _geometryLayer = new WpfCanvas { IsHitTestVisible = false };
            Panel.SetZIndex(_geometryLayer, 9300);
            _canvas.Children.Add(_geometryLayer);
        }

        private Color InkColor()
        {
            try { var da = _canvas.DefaultDrawingAttributes; if (da != null) return da.Color; }
            catch { }
            return Color.FromRgb(0x1A, 0x1A, 0x1A);
        }

        private SolidColorBrush InkBrush()
        {
            var brush = new SolidColorBrush(InkColor());
            brush.Freeze();
            return brush;
        }

        private SolidColorBrush HighlightBrush()
        {
            var brush = new SolidColorBrush(Color.FromRgb(216, 234, 255));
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
            catch { return 2.0; }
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

        private static Point Centroid(IList<Point> pts)
        {
            if (pts == null || pts.Count == 0) return new Point(0, 0);
            double x = 0, y = 0;
            foreach (Point p in pts) { x += p.X; y += p.Y; }
            return new Point(x / pts.Count, y / pts.Count);
        }

        private double baseWidth()
        {
            if (_basePts.Count == 0) return 100;
            return _basePts.Max(p => p.X) - _basePts.Min(p => p.X);
        }

        private static double Distance(Point a, Point b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static Point Midpoint(Point a, Point b)
        {
            return new Point((a.X + b.X) / 2.0, (a.Y + b.Y) / 2.0);
        }

        /// <summary>
        /// 圆弧默认中点：中点沿中垂线偏移一小段，避免三点共线时弧退化成直线，
        /// 让用户未手动拉中点前也能看到一段弧。
        /// </summary>
        private static Point DefaultArcMid(Point a, Point b)
        {
            Point mid = Midpoint(a, b);
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.001) return mid;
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

        /// <summary>由弧上三点求圆心、半径、方向与实际跨度；三点共线或半径过大返回 false。</summary>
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

        private void ReleaseAllCaptures()
        {
            _releasingCaptures = true;
            try
            {
                try { _canvas.ReleaseMouseCapture(); } catch { }
                try { _canvas.ReleaseStylusCapture(); } catch { }
                try { if (_activeTouchDevice != null) _canvas.ReleaseTouchCapture(_activeTouchDevice); } catch { }
            }
            finally { _releasingCaptures = false; }
        }

        private void Finish(bool keepGeometry, string notification)
        {
            if (_finished) return;
            _finished = true;

            try { ReleaseAllCaptures(); } catch { }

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
            try { _canvas.SizeChanged -= OnCanvasSizeChanged; } catch { }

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

            try { if (_tempLayer != null && _canvas.Children.Contains(_tempLayer)) _canvas.Children.Remove(_tempLayer); }
            catch { }
            _tempLayer = null;
            _gridOverlay = null;
            _menu = null;
            _menuRects.Clear();
            ClearPointPopup();
            ClearWorkDots();
            RemoveRubber();
            RemovePendingDot();
            RemoveArcMidHandle();
            _draggingArcMid = false;
            _closingArcPending = false;
            _arcCloseTapPending = false;
            _finishOnUp = false;
            _angleBadge = null;
            _angleText = null;
            _snapRing = null;
            _snapTarget = new Point(double.NaN, double.NaN);

            // 提交笔迹前先解除宿主的墨迹抑制：宿主在抑制期会把"新增笔迹"当残留剥掉
            // （StrokesChanged 兜底钩子 + StrokeCollected 最后一道闸门），
            // 图形必须在解除抑制之后写入，否则"完成即整体消失"。
            // 同一 UI 线程同步执行，解除到提交之间不会插入任何输入事件。
            try { _host.SetInkPreviewSuppressed(false); } catch { }

            try
            {
                if (_geometryLayer != null)
                {
                    bool has = _geometryLayer.Children.Count > 0;
                    if (keepGeometry && has)
                    {
                        // 转成真正的墨迹写入 Strokes：橡皮/套索/撤销才能操作立体图形。
                        // 不能把 _geometryLayer 留在画布上——Canvas 子元素不在 Strokes 里，
                        // 宿主的 EraseByPoint/EraseByStroke 与 Select 都碰不到它。
                        CommitStrokes(BuildAllStrokes());
                    }
                }
            }
            catch { }
            // 几何层只作为绘制期预览载体，收尾一律从画布移除
            try
            {
                if (_geometryLayer != null && _canvas.Children.Contains(_geometryLayer))
                    _canvas.Children.Remove(_geometryLayer);
            }
            catch { }
            _geometryLayer = null;

            try { _canvas.EditingMode = _previousEditingMode; } catch { }
            _suppressUntil = DateTime.Now.AddMilliseconds(SuppressMilliseconds);
            if (!string.IsNullOrEmpty(notification)) _host.ShowNotification(notification);
            try { Finished?.Invoke(this, EventArgs.Empty); } catch { }
        }
    }
}
