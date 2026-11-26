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
    /// 多边形绘制插件：向「图形」面板注册一个工具项（浮动栏 + 白板栏，卸载后消失），
    /// 工具项为竖排两个按钮——「多边形」（上）与「立体图形」（下，入口占位），
    /// 挂载后移动到函数 ƒ 按钮所在行的上一行末尾（ƒ 正上方），与左侧图标同行对齐、大小一致。
    /// 点击「多边形」进入临时绘制状态（临时显示网格线，Esc/闭合/切换模式后退出）。
    /// </summary>
    public class PolygonPlugin : IPlugin
    {
        private const string ToolId = "ink-canvas.polygon.shape-tool";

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
                Version = "1.0.0",
                Author = "muqiu",
                Description = "在「图形」面板新增「多边形」与「立体图形」工具项（浮动栏与白板栏同时生效）。" +
                              "多边形支持依次取点绘制折线/虚线/圆弧轮廓，取点结束后自动闭合；" +
                              "立体图形暂为占位入口。卸载插件后「图形」面板恢复原样。"
            };

            try
            {
                _host.RegisterShapeTool(ToolId, 100, BuildShapeTool);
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
                _host?.UnregisterShapeTool(ToolId);
            }
            catch { }

            _host?.Log("多边形插件已关闭", PluginLogLevel.Event);
        }

        // ===== 面板工具项：竖排 [多边形(上) / 立体图形(下)] =====

        // 图标几何在 26×26 坐标系内绘制，与按钮/Viewbox 尺寸 1:1，描边宽度真实可控。
        // 两个图标竖排共 52px，正好等于内置一行的高度（50px），保持行节奏与对齐。
        private const double IconCell = 26;          // 单图标占位边长
        private const double IconGlyph = 26;         // 图标绘制坐标系边长（1:1，线宽不失真）

        /// <summary>
        /// 工具项工厂（两个面板各调用一次）。按钮交互与函数插件一致：
        /// 必须在同一元素上按下、松开才生效，避免图形面板展开/收起时的“松开”误触。
        /// </summary>
        private UIElement BuildShapeTool()
        {
            var polygonButton = MakeButton(BuildPolygonGlyph(),
                "多边形：依次取点绘制轮廓，回到起点闭合；Esc 取消",
                OnPolygonPressed, OnPolygonReleased);
            var solidButton = MakeButton(BuildSolidGlyph(),
                "立体图形：功能开发中（入口占位）",
                OnSolidPressed, OnSolidReleased);

            var stack = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            stack.Children.Add(polygonButton);
            stack.Children.Add(solidButton);

            // 宿主按注册顺序把工具追加到面板末行（ƒ 之后会在其下方新建行）；
            // 需求要求位于 ƒ 正上方，故挂载后主动移动到 ƒ 所在行的上一行末尾。
            stack.Loaded += (s, e) =>
            {
                _host.Log("polygon: stack Loaded 触发，parent=" + (stack.Parent?.GetType().Name ?? "null"), PluginLogLevel.Trace);
                if (Environment.GetEnvironmentVariable("ICU_POLYGON_NO_MOVE") == "1") return; // 二分开关
                TryMoveAboveFunctionTool(stack, 0);
            };
            return stack;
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

        // ===== 移动到函数 ƒ 按钮正上方（ƒ 所在行的上一行末尾） =====

        /// <summary>
        /// 把工具项从宿主追加的位置移动到 ƒ 所在行的上一行末尾（即 ƒ 正上方），
        /// 并移除因此变空的宿主新建行，最后触发面板宽/高补偿重算。
        /// ƒ 尚未挂载时按 100ms 定时重试（最多 5 秒），最终找不到则保持宿主原位。
        /// </summary>
        private void TryMoveAboveFunctionTool(FrameworkElement self, int attempt)
        {
            try
            {
                if (_host == null) return;
                if (!(self.Parent is Panel currentRow)) return;
                if (!(currentRow.Parent is Panel panel)) return;

                int functionRowIndex = -1;
                for (int i = 0; i < panel.Children.Count; i++)
                {
                    if (panel.Children[i] is Panel row && RowContainsFunctionTool(row))
                    {
                        functionRowIndex = i;
                        break;
                    }
                }

                _host.Log("polygon: TryMove attempt=" + attempt + " fRow=" + functionRowIndex
                    + " curRowIdx=" + panel.Children.IndexOf(currentRow), PluginLogLevel.Trace);

                if (functionRowIndex < 0)
                {
                    // functiongraph 插件可能晚于本插件挂载：短暂重试后放弃（保持宿主原位，功能不受影响）
                    if (attempt < 50)
                    {
                        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                        timer.Tick += (s, e) =>
                        {
                            timer.Stop();
                            TryMoveAboveFunctionTool(self, attempt + 1);
                        };
                        timer.Start();
                    }
                    return;
                }

                // ƒ 在首行时其上方无行可插入，保持原位
                if (functionRowIndex == 0) return;

                if (!(panel.Children[functionRowIndex - 1] is Panel targetRow)) return;
                if (ReferenceEquals(targetRow, currentRow)) return; // 已在 ƒ 上一行（本就满足要求）

                currentRow.Children.Remove(self);
                targetRow.Children.Add(self);

                // 宿主新建的行若因此变空，一并移除，避免面板残留一条空行
                if (currentRow.Children.Count == 0)
                {
                    panel.Children.Remove(currentRow);
                }

                // 位置变化影响面板内容宽高，触发宿主重新补偿（否则图标会被等比压缩）。
                // 必须异步执行：Loaded 处于 WPF 布局 pass 中，此刻同步 Measure/改尺寸
                // 会与布局系统交互导致进程硬崩（StackOverflow，无异常日志）。
                _host.Log("polygon: 移动完成，调度异步 RefreshShapeToolLayout", PluginLogLevel.Trace);
                self.Dispatcher.BeginInvoke((Action)(() =>
                {
                    try
                    {
                        _host.RefreshShapeToolLayout();
                        _host.Log("polygon: RefreshShapeToolLayout 完成", PluginLogLevel.Trace);
                    }
                    catch (Exception ex)
                    {
                        _host.Log("polygon: Refresh 异常 " + ex.Message, PluginLogLevel.Warning);
                    }
                }), DispatcherPriority.Background);            }
            catch (Exception ex)
            {
                _host?.Log("多边形插件：移动工具位置失败 " + ex.Message, PluginLogLevel.Warning);
            }
        }

        /// <summary>判断某一行内是否是函数插件的 ƒ 按钮（与函数插件的按钮结构保持一致的识别逻辑）。</summary>
        private static bool RowContainsFunctionTool(Panel row)
        {
            foreach (UIElement child in row.Children)
            {
                if (IsFunctionTool(child)) return true;
            }
            return false;
        }

        private static bool IsFunctionTool(UIElement element)
        {
            if (element is TextBlock text) return text.Text == "ƒ";
            if (element is Viewbox viewbox && viewbox.Child is TextBlock vbChild) return vbChild.Text == "ƒ";
            if (element is Border border && border.Child is Viewbox bv && bv.Child is TextBlock borderChild)
                return borderChild.Text == "ƒ";
            if (element is FrameworkElement fe && fe.ToolTip is string tip && tip.Contains("函数")) return true;
            return false;
        }
    }
}
