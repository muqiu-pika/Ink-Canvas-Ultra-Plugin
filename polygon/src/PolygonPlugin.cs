using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Ink_Canvas.Plugins;

namespace Ink_Canvas.Plugins.Polygon
{
    /// <summary>
    /// 多边形绘制插件：向「图形」面板注册两个独立工具项（浮动栏 + 白板栏，卸载后消失）——
    /// 「立体图形」（入口占位）与「多边形」。挂载后分别归位到面板第 2 排、第 3 排的最右端：
    /// 第一排末尾为函数 ƒ（由函数插件负责归位），第二排末尾为立体图形，第三排末尾为多边形。
    /// 点击「多边形」进入临时绘制状态（临时显示网格线，Esc/闭合/切换模式后退出）。
    /// </summary>
    public class PolygonPlugin : IPlugin
    {
        private const string PolygonToolId = "ink-canvas.polygon.polygon-tool";
        private const string SolidToolId = "ink-canvas.polygon.solid-tool";
        private const int SolidRowIndex = 1;    // 第二横排（立体图形）
        private const int PolygonRowIndex = 2;  // 第三横排（多边形）

        public PluginManifest Manifest { get; private set; }

        private IPluginHost _host;
        private PolygonDrawingController _drawing;
        private DateTime _lastPolygonActivationUtc = DateTime.MinValue;
        private DateTime _lastSolidActivationUtc = DateTime.MinValue;
        private bool _polygonPressing;
        private bool _solidPressing;

        public void Initialize(IPluginHost host)
        {
            _host = host;
            Manifest = new PluginManifest
            {
                Id = "ink-canvas.polygon",
                Name = "多边形绘制",
                Version = "1.1.0",
                Author = "muqiu",
                Description = "在「图形」面板新增「多边形」与「立体图形」工具项（浮动栏与白板栏同时生效）。" +
                              "多边形支持依次取点绘制折线/虚线/圆弧轮廓，取点结束后自动闭合；" +
                              "立体图形暂为占位入口。卸载插件后「图形」面板恢复原样。"
            };

            try
            {
                _host.RegisterShapeTool(PolygonToolId, 100, BuildPolygonTool);
                _host.RegisterShapeTool(SolidToolId, 101, BuildSolidTool);
                _host.Log("多边形插件已注册「图形」面板工具", PluginLogLevel.Event);
            }
            catch (Exception ex)
            {
                _host.Log("多边形插件注册图形面板工具失败: " + ex.Message, PluginLogLevel.Error);
            }
        }

        public void Shutdown()
        {
            try
            {
                _drawing?.Cancel();
            }
            catch { }
            _drawing = null;

            try
            {
                _host?.UnregisterShapeTool(PolygonToolId);
                _host?.UnregisterShapeTool(SolidToolId);
            }
            catch { }

            _host?.Log("多边形插件已关闭", PluginLogLevel.Event);
        }

        // ===== 面板工具项：两个独立图标，分别归位到第二 / 第三横排末尾 =====

        // 图标几何在 26×26 坐标系内绘制，与按钮尺寸 1:1，描边宽度真实可控。
        // 每个图标是独立的 26×26 Border，放进宿主 50px 高的图标行后垂直居中，
        // 与内置矢量图标同为单行摆放，尺寸与行节奏完全一致。
        private const double IconCell = 26;          // 单图标占位边长（与内置图标显示尺寸一致）
        private const double IconGlyph = 26;         // 图标绘制坐标系边长（1:1，线宽不失真）

        /// <summary>多边形工具工厂：归位到第三横排末尾。</summary>
        private UIElement BuildPolygonTool()
        {
            var button = MakeButton(BuildPolygonGlyph(),
                "多边形：依次取点绘制轮廓，回到起点闭合；Esc 取消",
                OnPolygonPressed, OnPolygonReleased);
            AttachRowPlacement(button, PolygonRowIndex);
            return button;
        }

        /// <summary>立体图形工具工厂：归位到第二横排末尾。</summary>
        private UIElement BuildSolidTool()
        {
            var button = MakeButton(BuildSolidGlyph(),
                "立体图形：功能开发中（入口占位）",
                OnSolidPressed, OnSolidReleased);
            AttachRowPlacement(button, SolidRowIndex);
            return button;
        }

        /// <summary>
        /// 挂载后把工具从宿主追加的末行归位到指定行的最右端（按钮交互与函数插件一致：
        /// 必须在同一元素上按下、松开才生效，避免图形面板展开/收起时的“松开”误触）。
        /// </summary>
        private void AttachRowPlacement(FrameworkElement button, int rowIndex)
        {
            button.Loaded += (s, e) =>
            {
                if (Environment.GetEnvironmentVariable("ICU_POLYGON_NO_MOVE") == "1") return; // 二分开关
                MoveToRow(button, rowIndex, 0);

                // 归位后对齐到 ƒ 所在列（三行末尾 x 一致）
                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
                int tick = 0;
                t.Tick += (ds, de) =>
                {
                    tick++;
                    bool done = AlignToFunctionColumn(button);
                    if (done || tick >= 20) t.Stop();
                };
                t.Start();
            };
        }

        /// <summary>
        /// 把本工具在自己的行内水平定位，使「多边形 / 立体图形 / ƒ」三者的**右边缘**落在同一竖线。
        ///
        /// 面板各行内置图标数量不同（row0=5、row1=5、row2=6），行宽天然不一致。
        /// 因此以「三者中最靠右的那一行右边缘」为共同目标：较窄的行用正右边距补齐，
        /// 这样三个图标都对齐到同一条竖线，且不会互相重叠、也不会压住内置图标。
        /// </summary>
        private bool AlignToFunctionColumn(FrameworkElement self)
        {
            try
            {
                if (!(self.Parent is Panel myRow) || !(myRow.Parent is Panel panel)) return false;

                // 1) 收集所有参与对齐的目标右边缘：ƒ 与两个插件工具
                double maxRight = 0;
                bool foundAny = false;
                foreach (var child in panel.Children)
                {
                    if (!(child is Panel r)) continue;
                    foreach (UIElement item in r.Children)
                    {
                        if (!IsAlignTarget(item)) continue;
                        double right = OffsetToRightEdge(r, item);
                        if (double.IsNaN(right) || right <= 1) continue;
                        foundAny = true;
                        if (right > maxRight) maxRight = right;
                    }
                }
                if (!foundAny || maxRight <= 1) return false;

                // 2) 算本行中「不含自己」的内容宽度（自己左边缘的起始偏移，含行内 Spacing）
                double myLeft = 0;
                double myGap = GetRowSpacing(myRow);
                bool firstItem = true;
                foreach (UIElement item in myRow.Children)
                {
                    if (ReferenceEquals(item, self)) break;
                    if (!firstItem) myLeft += myGap;
                    firstItem = false;
                    myLeft += ItemSpan(item);
                }

                // 3) 让自身右边缘落在 maxRight：用右边距补齐差值（正数，不产生重叠）
                double span = ItemSpan(self) - self.Margin.Right - self.Margin.Left;
                double targetRightMargin = maxRight - myLeft - span;
                double current = self.Margin.Right;
                if (Math.Abs(targetRightMargin - current) < 0.5) return true;

                var mm = self.Margin;
                self.Margin = new Thickness(mm.Left, mm.Top, targetRightMargin, mm.Bottom);

                _host.Log("polygon对齐: row=" + panel.Children.IndexOf(myRow)
                          + " targetRight=" + maxRight.ToString("F1")
                          + " myLeft=" + myLeft.ToString("F1")
                          + " span=" + span.ToString("F1")
                          + " rightMargin " + current.ToString("F1") + " -> " + targetRightMargin.ToString("F1"),
                          PluginLogLevel.Trace);
                return true;
            }
            catch (Exception ex)
            {
                _host.Log("polygon对齐失败 " + ex.Message, PluginLogLevel.Warning);
                return true;
            }
        }

        /// <summary>需要参与竖向对齐的项：函数 ƒ 与多边形/立体图形两个插件工具。</summary>
        private static bool IsAlignTarget(UIElement item)
        {
            if (IsFunctionItem(item)) return true;
            var fe = item as FrameworkElement;
            if (fe?.ToolTip is string tip)
            {
                return tip.StartsWith("多边形") || tip.StartsWith("立体图形");
            }
            return false;
        }

        /// <summary>元素在行内占用的宽度（自身宽 + 左右外边距）。</summary>
        private static double ItemSpan(UIElement item)
        {
            var fe = item as FrameworkElement;
            if (fe == null) return 0;
            double w = fe.ActualWidth > 0 ? fe.ActualWidth : fe.Width;
            if (double.IsNaN(w)) w = 0;
            return w + fe.Margin.Left + fe.Margin.Right;
        }

        /// <summary>元素右边缘相对其所在行起始位置的偏移（含行内 Spacing）。</summary>
        private static double OffsetToRightEdge(Panel row, UIElement target)
        {
            double acc = 0;
            double gap = GetRowSpacing(row);
            bool first = true;
            foreach (UIElement item in row.Children)
            {
                if (!first) acc += gap;
                first = false;
                acc += ItemSpan(item);
                if (ReferenceEquals(item, target))
                {
                    var fe = item as FrameworkElement;
                    double right = fe != null ? fe.Margin.Right : 0;
                    return acc - right;   // 去掉右侧外边距，取真实右边缘
                }
            }
            return double.NaN;
        }

        /// <summary>用反射读取宿主行容器的 Spacing（iNKORE SimpleStackPanel 的扩展属性），读不到按 0 处理。</summary>
        private static double GetRowSpacing(Panel row)
        {
            try
            {
                var prop = row.GetType().GetProperty("Spacing");
                if (prop != null)
                {
                    object v = prop.GetValue(row);
                    if (v is double d) return d;
                }
            }
            catch { }
            return 0;
        }

        /// <summary>判断是否是函数插件的 ƒ 项。</summary>
        private static bool IsFunctionItem(object item)
        {
            if (item is TextBlock tb) return tb.Text == "ƒ";
            if (item is Border b)
            {
                if (b.Child is TextBlock t1) return t1.Text == "ƒ";
                if (b.Child is Viewbox v && v.Child is TextBlock t2) return t2.Text == "ƒ";
            }
            var fe = item as FrameworkElement;
            if (fe != null && fe.ToolTip is string tip && tip.Contains("函数")) return true;
            return false;
        }

        /// <summary>
        /// 把工具从宿主追加的末行移动到指定行（rowIndex，0 起）的最右端。
        /// 面板前三行由 XAML 预定义、始终存在；仍带短时重试以兼容面板晚就绪。
        /// 移动后若原行变空则一并移除，并异步触发宿主重算面板尺寸（Loaded 处于布局 pass 内，不可同步 Measure）。
        /// </summary>
        private void MoveToRow(FrameworkElement self, int rowIndex, int attempt)
        {
            try
            {
                if (_host == null) return;
                if (!(self.Parent is Panel currentRow)) return;
                if (!(currentRow.Parent is Panel panel)) return;

                if (rowIndex >= panel.Children.Count)
                {
                    if (attempt < 50) ScheduleRowMove(self, rowIndex, attempt + 1);
                    return;
                }
                if (!(panel.Children[rowIndex] is Panel targetRow)) return;

                bool alreadyAtEnd = ReferenceEquals(targetRow, currentRow)
                    && currentRow.Children.Count > 0
                    && ReferenceEquals(currentRow.Children[currentRow.Children.Count - 1], self);
                if (alreadyAtEnd) return;

                currentRow.Children.Remove(self);
                targetRow.Children.Add(self);

                // 宿主为插件新建的行若因此变空，移除它，避免面板残留空行
                if (currentRow.Children.Count == 0 && !ReferenceEquals(currentRow, targetRow))
                {
                    panel.Children.Remove(currentRow);
                }

                self.Dispatcher.BeginInvoke((Action)(() =>
                {
                    try { _host.RefreshShapeToolLayout(); }
                    catch { }
                }), DispatcherPriority.Background);
            }
            catch (Exception ex)
            {
                _host?.Log("多边形插件工具归位失败: " + ex.Message, PluginLogLevel.Warning);
            }
        }

        private void ScheduleRowMove(FrameworkElement self, int rowIndex, int attempt)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                MoveToRow(self, rowIndex, attempt);
            };
            timer.Start();
        }

        /// <summary>
        /// 用矢量 Path 构造图标按钮：不使用字体字形（字形随字体/系统渲染尺寸漂移，
        /// 与内置矢量图标对不齐），改用 PathGeometry + Stretch=Uniform 精确控制大小。
        /// 前景色不显式设置，继承宿主的 TextElement.Foreground（随面板主题切换）。
        /// </summary>
        private static Border MakeButton(UIElement glyph, string toolTip,
            Action onPressed, Action onReleased)
        {
            // 不再嵌套 Viewbox：Path 自身设 Stretch=Uniform + Width/Height 即可按比例填满，
            // 外层再套 Viewbox 会与固定的 Width/Height 形成测量约束冲突，
            // 实测导致按钮被量成 0x0（两个按钮坐标完全重合、图标不可见）。
            if (glyph is Path p)
            {
                p.Width = IconGlyph;
                p.Height = IconGlyph;
                p.Stretch = Stretch.Uniform;
                p.HorizontalAlignment = HorizontalAlignment.Center;
                p.VerticalAlignment = VerticalAlignment.Center;
            }

            var border = new Border
            {
                Width = IconCell,
                Height = IconCell,
                Child = glyph,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = toolTip,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            // 与宿主自家图形按钮一致：按下置位、同一元素松开才触发——
            // 避免图形面板展开/收起时的“松开”误触。
            border.MouseDown += (s, e) =>
            {
                if (e.ChangedButton == MouseButton.Left) onPressed();
            };
            border.MouseUp += (s, e) =>
            {
                if (e.ChangedButton == MouseButton.Left) onReleased();
            };
            border.TouchDown += (s, e) => onPressed();
            border.TouchUp += (s, e) =>
            {
                e.Handled = true;
                onReleased();
            };

            return border;
        }

        /// <summary>
        /// 让 Path 图标随宿主面板主题着色：
        /// 先给中性深色兜底（保证任何情况下可见），再 SetResourceReference 到前景色资源键，
        /// 资源存在时覆盖兜底色，主题切换自动跟随。
        /// </summary>
        private static Path BindStroke(Path path)
        {
            var fallback = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33));
            fallback.Freeze();
            path.Stroke = fallback;
            try
            {
                path.SetResourceReference(Shape.StrokeProperty, "FloatBarForeground");
            }
            catch { }
            return path;
        }

        /// <summary>多边形图标：正五边形轮廓 + 顶点圆点，表达“依次取点围成的多边形”。</summary>
        private static UIElement BuildPolygonGlyph()
        {
            var group = new GeometryGroup { FillRule = FillRule.Nonzero };

            // 正五边形（顶点朝上）。
            // 外接矩形与立方体图标严格一致：X=2..24、Y=2..24（22×22），
            // 保证 Viewbox 的 Uniform 缩放系数相同，两者显示尺寸与左右边缘一致。
            // 顶点按正五边形解析计算，关于中心 x=13 严格左右对称：
            //   中心 (13,13)，半径 11，顶点朝上
            const double cx = 13, cy = 13, R = 11;
            Point Pt(double deg)
            {
                double rad = (deg - 90) * Math.PI / 180.0;   // -90 使 0° 指向正上方
                return new Point(cx + R * Math.Cos(rad), cy + R * Math.Sin(rad));
            }
            var p0 = new Point(cx, cy - R);      // 顶点 (13, 2)
            var p1 = Pt(72);
            var p2 = Pt(144);
            var p3 = Pt(216);
            var p4 = Pt(288);
            // 把左右极值微调到统一的 2 / 24，确保外接矩形精确为 22 宽
            p1 = new Point(24, p1.Y);
            p4 = new Point(2, p4.Y);
            p2 = new Point(p2.X, 24);
            p3 = new Point(p3.X, 24);
            group.Children.Add(new LineGeometry(p0, p1));
            group.Children.Add(new LineGeometry(p1, p2));
            group.Children.Add(new LineGeometry(p2, p3));
            group.Children.Add(new LineGeometry(p3, p4));
            group.Children.Add(new LineGeometry(p4, p0));

            // 一条对角线，表达“多段取点围成的多边形”
            group.Children.Add(new LineGeometry(p4, p2));
            group.Freeze();
            // 说明：外接矩形 X=2..24、Y=2..24，与立方体图标完全一致。

            return BindStroke(new Path
            {
                Data = group,
                StrokeThickness = 1.3,
                StrokeLineJoin = PenLineJoin.Round,
                Stretch = Stretch.Uniform,
                Fill = Brushes.Transparent
            });
        }

        /// <summary>立体图形图标：等轴测立方体线框（顶面菱形 + 正面 + 侧面），明确表达“立体方块”。</summary>
        private static UIElement BuildSolidGlyph()
        {
            var group = new GeometryGroup { FillRule = FillRule.Nonzero };

            // 等轴测立方体：顶面菱形 + 正面 + 侧面，全部用 LineGeometry（描边稳定）。
            // 外接矩形与多边形图标严格一致：X=2..24、Y=2..24，保证两者缩放后宽度相同、左右边缘对齐。
            var t = new Point(13, 2);       // 顶面后点
            var l = new Point(2, 8);        // 顶面左点
            var r = new Point(24, 8);       // 顶面右点
            var c = new Point(13, 14);      // 顶面前点（中心交点）
            var lb = new Point(2, 18);      // 左下点
            var rb = new Point(24, 18);     // 右下点
            var b = new Point(13, 24);      // 底部前点

            // 顶面菱形四条边
            group.Children.Add(new LineGeometry(t, l));
            group.Children.Add(new LineGeometry(t, r));
            group.Children.Add(new LineGeometry(l, c));
            group.Children.Add(new LineGeometry(r, c));
            // 正面左竖边 + 底左斜边
            group.Children.Add(new LineGeometry(l, lb));
            group.Children.Add(new LineGeometry(lb, b));
            // 正面右竖边 + 底右斜边
            group.Children.Add(new LineGeometry(r, rb));
            group.Children.Add(new LineGeometry(rb, b));
            // 中心竖棱
            group.Children.Add(new LineGeometry(c, b));
            group.Freeze();

            return BindStroke(new Path
            {
                Data = group,
                StrokeThickness = 1.3,
                StrokeLineJoin = PenLineJoin.Round,
                Stretch = Stretch.Uniform,
                Fill = Brushes.Transparent
            });
        }

        // ===== 按钮激活（按下置位 + 松开才触发；触摸提升出的 MouseUp 由短时抑制去重） =====

        private void OnPolygonPressed()
        {
            _polygonPressing = true;
        }

        private void OnPolygonReleased()
        {
            if (!_polygonPressing) return;
            _polygonPressing = false;
            ActivatePolygon();
        }

        private void OnSolidPressed()
        {
            _solidPressing = true;
        }

        private void OnSolidReleased()
        {
            if (!_solidPressing) return;
            _solidPressing = false;
            ActivateSolidPlaceholder();
        }

        private void ActivatePolygon()
        {
            // 一次触摸会同时产生 TouchUp 与提升出的 MouseUp：短时抑制避免启动两次
            DateTime now = DateTime.UtcNow;
            if (now - _lastPolygonActivationUtc < TimeSpan.FromMilliseconds(600)) return;
            _lastPolygonActivationUtc = now;

            try
            {
                // 上一次绘制还没结束时再点工具，先安全收尾，避免两套输入钩子并存
                if (_drawing != null)
                {
                    _drawing.Cancel();
                    _drawing = null;
                }

                if (_host.GetInkCanvas() == null)
                {
                    _host.ShowNotification("多边形绘制：当前画布不可用");
                    return;
                }

                _drawing = new PolygonDrawingController(_host);
                PolygonDrawingController finishedSource = _drawing;
                _drawing.Finished += (s, e) =>
                {
                    if (ReferenceEquals(_drawing, finishedSource)) _drawing = null;
                };
                _drawing.Start();
            }
            catch (Exception ex)
            {
                _host.Log("多边形绘制：启动失败 " + ex, PluginLogLevel.Error);
                _host.ShowNotification("多边形绘制：启动失败（" + ex.Message + "）");
                _drawing = null;
            }
        }

        private void ActivateSolidPlaceholder()
        {
            DateTime now = DateTime.UtcNow;
            if (now - _lastSolidActivationUtc < TimeSpan.FromMilliseconds(600)) return;
            _lastSolidActivationUtc = now;

            _host?.ShowNotification("立体图形：功能开发中（入口占位）");
        }

    }
}
